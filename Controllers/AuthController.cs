using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MiApi.Components;
using MiApi.Dtos;
using MiApi.Models;
using MiApi.Services.AuthService;
using MiApi.Services.AuthService.Jwt.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore.Metadata.Internal;

namespace MiApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly IAuthService _authService;

        private const string RefreshCookie = "refreshToken";

        private readonly IConfiguration _configuration;

        private readonly UserManager<User> _userManager;

        public AuthController(IAuthService authService, IConfiguration configuration, UserManager<User> userManager)
        {
            _authService = authService;
            _configuration = configuration;
            _userManager = userManager;
        }

        private void SetRefreshCookie(string refreshToken) =>
        Response.Cookies.Append(RefreshCookie, refreshToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Expires = DateTimeOffset.UtcNow.AddDays(7),   // igual que RefreshTokenDays
            Path = "/api/auth"
        });

        private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();



        // POST api/auth/register
        [HttpPost("register")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> Register([FromBody] UserDto user)
        {
            try
            {
                var message = await _authService.RegisterAsync(user);
                return Ok(new { message });
            }
            catch (RegistrationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        // POST api/auth/login
        [HttpPost("login")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginDto loginDto)
        {
            try
            {
                var auth = await _authService.LoginAsync(loginDto, HttpContext.Connection.RemoteIpAddress?.ToString());

                SetRefreshCookie(auth.RefreshToken);

                // El refresh token NO va en el JSON
                return Ok(new { accessToken = auth.AccessToken, expiresAt = auth.AccessTokenExpiresAt });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { error = ex.Message });
            }
        }

        [HttpPost("refresh")]
        [AllowAnonymous]
        public async Task<IActionResult> Refresh()
        {
            var refreshToken = Request.Cookies[RefreshCookie];
            if (string.IsNullOrEmpty(refreshToken))
                return Unauthorized(new { error = "Sesión inválida." });

            var auth = await _authService.RefreshAsync(refreshToken, Ip);

            SetRefreshCookie(auth.RefreshToken);   // rotación: se reemplaza la cookie
            return Ok(new { accessToken = auth.AccessToken, expiresAt = auth.AccessTokenExpiresAt });
        }


        [HttpPost("logout")]
        [AllowAnonymous]
        public async Task<IActionResult> Logout()
        {
            var refreshToken = Request.Cookies[RefreshCookie];
            if (!string.IsNullOrEmpty(refreshToken))
                await _authService.LogoutAsync(refreshToken);

            Response.Cookies.Delete(RefreshCookie, new CookieOptions { Path = "/api/auth" });
            return NoContent();
        }

        public record RefreshRequest([Required] string RefreshToken);

        // GET api/auth/confirm-email?userId=...&token=...
        [HttpGet("confirm-email")]
        [AllowAnonymous]
        [Produces("text/html")]
        public async Task<IActionResult> ConfirmEmail([FromQuery] string userId, [FromQuery] string token)
        {
            var result = await _authService.ConfirmEmailAsync(userId, token);

            if (!result.Succeeded)
            {
                var error = string.Join(" ", result.Errors.Select(e => e.Description));
                return BuildPage(false, "No se pudo confirmar", error);
            }

            return 
                BuildPage(true, "¡Correo confirmado!", "Tu cuenta ya está activa. Ya puedes iniciar sesión.");
        }


        [HttpGet("page-change-password")]
        [AllowAnonymous]
        [Produces("text/html")]

        public async Task<IActionResult> PageChangePassword([FromQuery] string email, [FromQuery] string token, [FromQuery] string b)
        {
            var invalid = BuildPage(false, "Enlace no válido",
                "El enlace venció o no es válido. Solicítalo de nuevo desde este mismo navegador.");

            if (!IsBoundToThisBrowser(b)) return invalid;

            var user = await _userManager.FindByEmailAsync(email);
            if (user is null) return invalid;

            // Verifica el token SIN consumirlo
            string rawToken;
            try { rawToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token)); }
            catch (FormatException) { return invalid; }

            var tokenOk = await _userManager.VerifyUserTokenAsync(
                user,
                _userManager.Options.Tokens.PasswordResetTokenProvider,
                UserManager<User>.ResetPasswordTokenPurpose, // cambia por tu clase de usuario
                rawToken);

            if (!tokenOk) return invalid;

            return BuildPageResetPassword(token, user.Email, b);

        }

        private bool IsBoundToThisBrowser(string? bind)
        {
            if (!Request.Cookies.TryGetValue("pwd_reset_bind", out var secret) || string.IsNullOrEmpty(bind))
                return false;

            try
            {
                var expected = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
                var received = Convert.FromHexString(bind);
                return CryptographicOperations.FixedTimeEquals(expected, received);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private ContentResult HtmlPage(string html) =>
            Content(html, "text/html; charset=utf-8");



        [HttpPost("reset-password")]
        [AllowAnonymous]
        public async Task<IActionResult> ResetPassword([FromForm] ResetPasswordForm form)
        {
            var fail = BuildPage(false, "No se pudo actualizar",
                "El enlace venció o no es válido. Solicítalo de nuevo desde este mismo navegador.");

            if (!IsBoundToThisBrowser(form.Bind)) return fail;

            if (form.NewPassword != form.ConfirmPassword)
                return BuildPageResetPassword(form.Token, form.Email, form.Bind,
                    "Las contraseñas no coinciden.");

            var result = await _authService.ResetPassword(form.NewPassword, form.Email, form.Token);

            if (!result.Succeeded)
            {
                // Errores de política (longitud, mayúsculas...) se muestran en la card;
                // los de token inválido caen en "fail"
                var policyError = result.Errors.FirstOrDefault(e => e.Code.StartsWith("Password"));
                return policyError is not null
                    ? BuildPageResetPassword(form.Token, form.Email, form.Bind, policyError.Description)
                    : fail;
            }

            Response.Cookies.Delete("pwd_reset_bind");
            return BuildPage(true, "Contraseña actualizada",
                "Tu contraseña se cambió correctamente. Ya puedes iniciar sesión.");
        }

        [HttpPost("forgot-password")]
        [AllowAnonymous]

        public async Task<IActionResult> Forgot([FromBody] string email)
        {

            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Response.Cookies.Append("pwd_reset_bind", secret, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                MaxAge = TimeSpan.FromMinutes(30)
            });

            await _authService.VerifyUserByEmail(email, secret);

            return Ok(new { message = "Si el correo existe, recibirás un enlace." });

        }



        private static IActionResult BuildPage(bool success, string title, string message)
        {

            var parameters = new Dictionary<string, object?>
            {
                [nameof(StatusPage.Success)] = success,
                [nameof(StatusPage.Title)] = title,
                [nameof(StatusPage.Message)] = message,
            };

            return AsActionResult(new RazorComponentResult<StatusPage>(parameters));
        }

        private static IActionResult BuildPageResetPassword(string? token, string? email, string? bind, string? error = null)
        {
            var parameters = new Dictionary<string, object?>
            {
                [nameof(ResetPasswordPage.Token)] = token,
                [nameof(ResetPasswordPage.Email)] = email,
                [nameof(ResetPasswordPage.Bind)] = bind,
                [nameof(ResetPasswordPage.Error)] = error
            };

            return AsActionResult(new RazorComponentResult<ResetPasswordPage>(parameters));
        }


        //Helpers

        private static IActionResult AsActionResult(IResult result) =>
            new ResultActionResult(result);

        private sealed class ResultActionResult(IResult result) : IActionResult
        {
            public Task ExecuteResultAsync(ActionContext context) =>
                result.ExecuteAsync(context.HttpContext);
        }
    }
}