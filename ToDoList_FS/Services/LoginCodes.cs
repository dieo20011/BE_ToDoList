using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using ToDoList_FS.Model;

namespace ToDoList_FS.Services;

public sealed class LoginCodes(IMemoryCache cache, IConfiguration config)
{
    private sealed record Pending(User User, byte[] Digest)
    {
        public int Attempts { get; set; }
    }

    private readonly object gate = new();
    public bool Enabled => config.GetValue<bool>("AUTH_EMAIL_OTP");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private byte[] Digest(string id, string code) =>
        HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(id + code));

    public bool AllowAttempt(string name)
    {
        var bucket = "login:" + name.Trim().ToUpperInvariant();
        lock (gate)
        {
            if (!cache.TryGetValue(bucket, out int[]? count) || count == null)
                count = cache.Set(bucket, new int[1], TimeSpan.FromMinutes(5));
            return ++count[0] <= 10;
        }
    }

    public async Task<string?> Send(User user)
    {
        var sender = config["SMTP_USER"];
        var password = config["SMTP_APP_PASSWORD"];
        if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(password) ||
            !MailAddress.TryCreate(user.Email, out var recipient)) throw new InvalidOperationException();
        var bucket = "otp:" + recipient.Address.ToUpperInvariant();
        var id = Guid.NewGuid().ToString("N");
        lock (gate)
        {
            if (cache.TryGetValue("cooldown:" + bucket, out _)) return null;
            cache.Set("cooldown:" + bucket, true, TimeSpan.FromMinutes(1));
        }
        var code = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
        using var message = new MailMessage(new MailAddress(sender), recipient) {
            Subject = "Mã xác nhận Panda",
            Body = $"Mã xác nhận của bạn là {code}. Mã có hiệu lực 5 phút. Không chia sẻ mã này với bất kỳ ai."
        };
        using var smtp = new SmtpClient("smtp.gmail.com", 587) {
            EnableSsl = true, Credentials = new NetworkCredential(sender, password)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await smtp.SendMailAsync(message, timeout.Token);
        lock (gate)
        {
            var ttl = TimeSpan.FromMinutes(5);
            var account = "pending:" + (user.Id ?? "signup:" + user.UserName);
            if (cache.TryGetValue(account, out string? old) && old != null) cache.Remove(old);
            cache.Set(account, id, ttl);
            cache.Set(id, new Pending(user, Digest(id, code)), ttl);
        }
        return id;
    }

    public User? Consume(VerifyLoginRequest request)
    {
        lock (gate)
        {
            if (!cache.TryGetValue(request.ChallengeId, out Pending? item) || item == null) return null;
            var valid = CryptographicOperations.FixedTimeEquals(item.Digest, Digest(request.ChallengeId, request.Code));
            if (valid || ++item.Attempts >= 5) cache.Remove(request.ChallengeId);
            return valid ? item.User : null;
        }
    }
}
