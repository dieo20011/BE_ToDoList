using Microsoft.AspNetCore.RateLimiting;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
﻿using Microsoft.AspNetCore.Mvc;
using ToDoList_FS.Model;
using ToDoList_FS.Services;
using System.Collections.Generic;

namespace ToDoList_FS.Controllers
{
    [Route("api/auth")]
    [ApiController, Authorize]
    public class AuthController : BaseAPIController
    {
        private string Owner => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
        public readonly MongoDBService _mongoDbSVC;
        private readonly ICloudinaryService _cloudinaryService;

        private readonly LoginCodes codes;
        public AuthController(LoginCodes loginCodes, MongoDBService mongoDbSVC, ICloudinaryService cloudinaryService)
        {
            codes = loginCodes;
            _mongoDbSVC = mongoDbSVC;
            _cloudinaryService = cloudinaryService;
        }
        //Get User By Id
        [HttpGet("user/{id}")]
        public async Task<IActionResult> GetUserById(string id)
        {
            if (id != Owner) return Forbid();
            var user = await _mongoDbSVC.GetUserById(id);
            if(user == null)
            {
                return NotFound("User not found");
            }
            return SuccessResult(new { 
                id = user.Id, 
                fullname = user.FullName, 
                username = user.UserName, 
                email = user.Email,
                avatar = user.Avatar 
            });
        }
        //Update User Information
        [HttpPut("update-info/{id}")]
        public async Task<IActionResult> UpdateUser(string id, [FromBody] UserUpdateRequest request)
        {
            if (id != Owner) return Forbid();
            if ((await _mongoDbSVC.GetUserById(id))?.Email != request.Email) return ErrorResult("Email changes require verification.");
            // Kiểm tra từng trường và tạo thông báo lỗi cụ thể
            List<string> missingFields = new List<string>();
            
            if(string.IsNullOrWhiteSpace(request.FullName))
                missingFields.Add("FullName");
            
            if(string.IsNullOrWhiteSpace(request.UserName))
                missingFields.Add("UserName");
            
            if(string.IsNullOrWhiteSpace(request.Email))
                missingFields.Add("Email");
            
            if(missingFields.Count > 0)
            {
                string errorMessage = $"The following fields cannot be empty: {string.Join(", ", missingFields)}";
                return ErrorResult(errorMessage);
            }
            
            var isUpdated = await _mongoDbSVC.UpdateUser(id, request.FullName, request.UserName, request.Email, request.Avatar);
            if(!isUpdated)
            {
                return NotFound("User not found");
            }
            return SuccessResult("Update success");
        }

        //Update User Information with Image Upload
        [HttpPut("update-info-with-image/{id}")]
        public async Task<IActionResult> UpdateUserWithImage(string id, [FromForm] UserUpdateWithImageRequest request)
        {
            if (id != Owner) return Forbid();
            if ((await _mongoDbSVC.GetUserById(id))?.Email != request.Email) return ErrorResult("Email changes require verification.");
            try
            {
                // Kiểm tra từng trường và tạo thông báo lỗi cụ thể
                List<string> missingFields = new List<string>();
                
                if(string.IsNullOrWhiteSpace(request.FullName))
                    missingFields.Add("FullName");
                
                if(string.IsNullOrWhiteSpace(request.UserName))
                    missingFields.Add("UserName");
                
                if(string.IsNullOrWhiteSpace(request.Email))
                    missingFields.Add("Email");
                
                if(missingFields.Count > 0)
                {
                    string errorMessage = $"The following fields cannot be empty: {string.Join(", ", missingFields)}";
                    return ErrorResult(errorMessage);
                }

                string avatarUrl = string.Empty;

                // Xử lý upload ảnh nếu có
                if (request.AvatarFile != null)
                {
                    try
                    {
                        avatarUrl = await _cloudinaryService.UploadImageAsync(request.AvatarFile, "user-avatars");
                    }
                    catch (ArgumentException ex)
                    {
                        return ErrorResult($"Image upload error: {ex.Message}");
                    }
                    catch (Exception)
                    {
                        return ErrorResult("Failed to upload image.");
                    }
                }

                // Cập nhật thông tin user
                var isUpdated = await _mongoDbSVC.UpdateUser(id, request.FullName, request.UserName, request.Email, avatarUrl);
                if(!isUpdated)
                {
                    // Nếu upload ảnh thành công nhưng update user thất bại, xóa ảnh đã upload
                    if (!string.IsNullOrEmpty(avatarUrl))
                    {
                        await _cloudinaryService.DeleteImageAsync(avatarUrl);
                    }
                    return NotFound("User not found");
                }

                return SuccessResult(new { 
                    message = "Update success", 
                    avatarUrl = avatarUrl 
                });
            }
            catch (Exception ex)
            {
                return ErrorResult("Could not update profile.");
            }
        }

        //Update User Password
        [EnableRateLimiting("auth"), HttpPut("{id}/change-password")]
        public async Task<IActionResult> UpdatePassword(string id, [FromBody] PasswordUpdateRequest request)
        {
            if (id != Owner) return Forbid();
            // Kiểm tra từng trường và tạo thông báo lỗi cụ thể
            List<string> missingFields = new List<string>();
            
            if(string.IsNullOrWhiteSpace(request.OldPassword))
                missingFields.Add("OldPassword");
            
            if(string.IsNullOrWhiteSpace(request.NewPassword))
                missingFields.Add("NewPassword");
            
            if(missingFields.Count > 0)
            {
                string errorMessage = $"The following fields cannot be empty: {string.Join(", ", missingFields)}";
                return ErrorResult(errorMessage);
            }

            if (!Strong(request.NewPassword) || request.NewPassword == request.OldPassword) return ErrorResult(PasswordRule);
            var isUpdated = await _mongoDbSVC.UpdatePassword(id, request.OldPassword, request.NewPassword);

            return isUpdated 
                ? SuccessResult("Cập nhật mật khẩu thành công.") 
                : ErrorResult("Không thể cập nhật mật khẩu. Vui lòng kiểm tra lại mật khẩu cũ.");
        }

        private const string PasswordRule = "Use a new password with 12+ characters, upper and lower case, a digit and up to 72 UTF-8 bytes.";
        private static bool Strong(string value) =>
            value.Length >= 12 && Encoding.UTF8.GetByteCount(value) <= 72 &&
            value.Any(char.IsAsciiLetterUpper) && value.Any(char.IsAsciiLetterLower) && value.Any(char.IsAsciiDigit) &&
            !value.Contains('\0');

        [AllowAnonymous, EnableRateLimiting("auth"), HttpPost("register")]
        public async Task<IActionResult> Register(UserSignUpRequest input)
        {
            if (!Strong(input.Password)) return ErrorResult(PasswordRule);
            if (!Regex.IsMatch(input.UserName, @"^[a-zA-Z0-9_.@-]{3,64}\z") ||
                input.FullName.Trim().Length is < 1 or > 100 || input.Email.Length > 254 ||
                !MailAddress.TryCreate(input.Email, out var address) || address.Address != input.Email)
                return ErrorResult("Check your username, full name and email.");
            var user = new Model.User { UserName = input.UserName, Email = input.Email.Trim().ToLowerInvariant(), FullName = input.FullName.Trim() };
            if (await _mongoDbSVC.AccountExists(user)) return ErrorResult("Cannot register these account details.");
            user.Password = BCrypt.Net.BCrypt.HashPassword(input.Password);
            return await Begin(user);
        }

        [AllowAnonymous, EnableRateLimiting("auth"), HttpPost("login")]
        public async Task<IActionResult> Login(UserLoginRequest input)
        {
            if (input.UserName.Length > 254 || input.Password.Length > 1024)
                return ErrorResult("Invalid username or password.");
            if (!codes.AllowAttempt(input.UserName)) return StatusCode(429);
            var user = await _mongoDbSVC.Authenticate(input.UserName, input.Password);
            return user == null ? ErrorResult("Invalid username or password.") : await Begin(user);
        }

        private async Task<IActionResult> Begin(Model.User user)
        {
            if (!codes.Enabled) return await Finish(user, false);
            try
            {
                var id = await codes.Send(user);
                return id == null ? ErrorResult("Wait one minute before requesting another code.") :
                    SuccessResult(new { challengeId = id });
            }
            catch (Exception ex) when (ex is SmtpException or InvalidOperationException or OperationCanceledException or FormatException)
            {
                return StatusCode(503, new { errorMessage = "Cannot send verification email. Please try again later." });
            }
        }

        [AllowAnonymous, EnableRateLimiting("auth"), HttpPost("verify")]
        public async Task<IActionResult> Verify(VerifyLoginRequest request)
        {
            var user = codes.Consume(request);
            return user == null ? ErrorResult("Invalid or expired code.") : await Finish(user, true);
        }

        private async Task<IActionResult> Finish(Model.User user, bool verified)
        {
            Response.Headers.CacheControl = "no-store";
            var token = await _mongoDbSVC.CompleteLogin(user, verified);
            return token == null ? ErrorResult("Account changed. Please start again.") : SuccessResult(token);
        }
    }
}
