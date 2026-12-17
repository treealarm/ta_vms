namespace web_srv;

/// <summary>
/// Validation rules for accounts in the Keycloak realm. The realm has no password policy of its own
/// (Keycloak would refuse to import the initial admin/admin under one), so VMS holds new passwords
/// to this instead; the client checks the same rule before asking the server.
/// </summary>
public static class RealmUserRules
{
  public const int MinPasswordLength = 8;

  public static string NormalizeUsername(string? username) => username?.Trim() ?? "";

  public static bool TooShort(string password) => password.Length < MinPasswordLength;

  public static bool SameAsUsername(string password, string username) =>
    string.Equals(password, username, StringComparison.OrdinalIgnoreCase);

  public static (string Code, string Error)? PasswordProblem(string password, string username)
  {
    if (TooShort(password))
      return ("too_short", $"The password must be at least {MinPasswordLength} characters long");
    if (SameAsUsername(password, username))
      return ("same_as_username", "The password must differ from the username");
    return null;
  }
}
