using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MiApi.Dtos;
using MiApi.Models;
using MiApi.Services.AuthService;
using MiApi.Services.AuthService.Jwt.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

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
                return Content(BuildPage(false, "No se pudo confirmar", error), "text/html; charset=utf-8");
            }

            return Content(
                BuildPage(true, "¡Correo confirmado!", "Tu cuenta ya está activa. Ya puedes iniciar sesión."),
                "text/html; charset=utf-8");
        }


        [HttpGet("page-change-password")]
        [AllowAnonymous]
        [Produces("text/html")]

        public async Task<IActionResult> PageChangePassword([FromQuery] string email, [FromQuery] string token, [FromQuery] string b)
        {
            var invalid = HtmlPage(BuildPage(false, "Enlace no válido",
                "El enlace venció o no es válido. Solicítalo de nuevo desde este mismo navegador."));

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

            return HtmlPage(BuildPageResetPassword(token, user.Email, b));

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
            var fail = HtmlPage(BuildPage(false, "No se pudo actualizar",
                "El enlace venció o no es válido. Solicítalo de nuevo desde este mismo navegador."));

            if (!IsBoundToThisBrowser(form.Bind)) return fail;

            if (form.NewPassword != form.ConfirmPassword)
                return HtmlPage(BuildPageResetPassword(form.Token, form.Email, form.Bind,
                    "Las contraseñas no coinciden."));

            var result = await _authService.ResetPassword(form.NewPassword, form.Email, form.Token);

            if (!result.Succeeded)
            {
                // Errores de política (longitud, mayúsculas...) se muestran en la card;
                // los de token inválido caen en "fail"
                var policyError = result.Errors.FirstOrDefault(e => e.Code.StartsWith("Password"));
                return policyError is not null
                    ? HtmlPage(BuildPageResetPassword(form.Token, form.Email, form.Bind, policyError.Description))
                    : fail;
            }

            Response.Cookies.Delete("pwd_reset_bind");
            return HtmlPage(BuildPage(true, "Contraseña actualizada",
                "Tu contraseña se cambió correctamente. Ya puedes iniciar sesión."));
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



        private string BuildPage(bool success, string title, string message)
        {
            var color = success ? "#16a34a" : "#dc2626";
            var icon = success ? "✓" : "✕";
            var loginUrl = WebUtility.HtmlEncode(_configuration["App:FrontendUrl"] + "/login");

            return $$"""
    <!DOCTYPE html>
    <html lang="es">
    <head>
      <meta charset="utf-8">
      <meta name="viewport" content="width=device-width, initial-scale=1">
      <title>{{WebUtility.HtmlEncode(title)}}</title>
      <style>
        * { box-sizing: border-box; }
        body {
          margin: 0; min-height: 100vh; display: flex;
          align-items: center; justify-content: center;
          background: #f3f4f6; font-family: system-ui, sans-serif;
        }
        .card {
          background: #fff; max-width: 420px; width: 90%;
          padding: 40px 32px; border-radius: 16px; text-align: center;
          box-shadow: 0 10px 30px rgba(0,0,0,.1);
        }
        .icon {
          width: 72px; height: 72px; margin: 0 auto 20px;
          border-radius: 50%; background: {{color}}; color: #fff;
          font-size: 40px; line-height: 72px;
        }
        h1 { margin: 0 0 12px; font-size: 24px; color: #111827; }
        p { margin: 0 0 28px; color: #6b7280; line-height: 1.5; }
        a.btn {
          display: inline-block; padding: 12px 28px; border-radius: 8px;
          background: {{color}}; color: #fff; text-decoration: none; font-weight: 600;
        }
      </style>
    </head>
    <body>
      <div class="card">
        <div class="icon">{{icon}}</div>
        <h1>{{WebUtility.HtmlEncode(title)}}</h1>
        <p>{{WebUtility.HtmlEncode(message)}}</p>
        <a class="btn" href="{{loginUrl}}">Ir a iniciar sesión</a>
      </div>
    </body>
    </html>
    """;
        }

    private string BuildPageResetPassword(string? token, string? email, string? bind, string? error = null)
        {
                     var color = "#2563eb";
            var errorHtml = string.IsNullOrEmpty(error)
                ? ""
                : $"<div class=\"error\">{WebUtility.HtmlEncode(error)}</div>";

            return $$"""
    <!DOCTYPE html>
    <html lang="es">
    <head>
      <meta charset="utf-8">
      <meta name="viewport" content="width=device-width, initial-scale=1">
      <title>Restablecer contraseña</title>
      <style>
        * { box-sizing: border-box; }
        body {
          margin: 0; min-height: 100vh; display: flex;
          align-items: center; justify-content: center;
          background: #f3f4f6; font-family: system-ui, sans-serif;
        }
        .card {
          background: #fff; max-width: 420px; width: 90%;
          padding: 40px 32px; border-radius: 16px; text-align: center;
          box-shadow: 0 10px 30px rgba(0,0,0,.1);
        }
        .icon {
          width: 72px; height: 72px; margin: 0 auto 20px;
          border-radius: 50%; background: {{color}}; color: #fff;
          font-size: 34px; line-height: 72px;
        }
        h1 { margin: 0 0 12px; font-size: 24px; color: #111827; }
        p { margin: 0 0 24px; color: #6b7280; line-height: 1.5; }
        form { text-align: left; }
        label { display: block; margin: 14px 0 6px; font-size: 14px; font-weight: 600; color: #374151; }
        input[type=password], input[type=text] {
          width: 100%; padding: 12px 14px; font-size: 16px;
          border: 1px solid #d1d5db; border-radius: 8px;
        }
        input:focus { outline: 2px solid {{color}}; outline-offset: 1px; border-color: transparent; }
        .error {
          margin-top: 16px; padding: 10px 12px; border-radius: 8px;
          background: #fee2e2; color: #b91c1c; font-size: 14px;
        }
        button.btn {
          width: 100%; margin-top: 24px; padding: 12px 28px; border: 0;
          border-radius: 8px; background: {{color}}; color: #fff;
          font-size: 16px; font-weight: 600; cursor: pointer;
        }
        button.btn:hover { filter: brightness(.92); }
      </style>
    </head>
    <body>
      <div class="card">
        <div class="icon">🔒</div>
        <h1>Restablecer contraseña</h1>
        <p>Crea una nueva contraseña para <strong>{{WebUtility.HtmlEncode(email ?? "")}}</strong>.</p>

        <form method="post" action="/api/auth/reset-password">
          <input type="hidden" name="Token" value="{{WebUtility.HtmlEncode(token ?? "")}}">
          <input type="hidden" name="Email" value="{{WebUtility.HtmlEncode(email ?? "")}}">
          <input type="hidden" name="Bind"  value="{{WebUtility.HtmlEncode(bind ?? "")}}">

          <label for="p1">Nueva contraseña</label>
          <input id="p1" type="password" name="NewPassword" minlength="8" required autocomplete="new-password">

          <label for="p2">Confirmar contraseña</label>
          <input id="p2" type="password" name="ConfirmPassword" minlength="8" required autocomplete="new-password">

          {{errorHtml}}

          <button class="btn" type="submit">Guardar contraseña</button>
        </form>
      </div>
    </body>
    </html>
    """;
        }
    }
}