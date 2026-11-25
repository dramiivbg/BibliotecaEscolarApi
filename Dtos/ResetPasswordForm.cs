using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

namespace MiApi.Dtos
{
    public class ResetPasswordForm
    {
        [Required]
        public string Email { get; set; }


        [Required]
        public string Token { get; set; }


        [Required]
        public string Bind { get; set; }

        [Required]
        public string NewPassword { get; set; }

        [Required]
        public string ConfirmPassword { get; set; }
    }
}