namespace web_srv;

/// <summary>
/// Validation rules for accounts in the Keycloak realm. The realm has no password policy of its own,
/// and VMS puts no rules on a password beyond it being non-empty; the client checks the same before
/// asking the server.
/// </summary>
public static class RealmUserRules
{
  public static string NormalizeUsername(string? username) => username?.Trim() ?? "";

  public static (string Code, string Error)? PasswordProblem(string? password) =>
    string.IsNullOrEmpty(password)
      ? ("password_required", "A password is required")
      : null;
}
