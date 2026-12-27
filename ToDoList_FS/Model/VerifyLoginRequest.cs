using System.ComponentModel.DataAnnotations;

namespace ToDoList_FS.Model;

public sealed record VerifyLoginRequest(
    [Required, RegularExpression("^[a-f0-9]{32}$")] string ChallengeId,
    [Required, RegularExpression("^[0-9]{6}$")] string Code);
