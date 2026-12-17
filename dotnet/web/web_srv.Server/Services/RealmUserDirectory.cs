using KeycloakAdmin;
using web_srv.Types.Dto;
using RoleConstants = web_srv.Authentication.RoleConstants;

namespace web_srv;

/// <summary>
/// Reads users and roles of the Keycloak realm. Shared by the forgiving user list that feeds
/// dropdowns (AuthController) and the administrative page, which needs the real error when the
/// identity provider does not answer instead of an empty list.
/// </summary>
public static class RealmUserDirectory
{
  public static async Task<IReadOnlyList<RealmUserDto>> ListAsync(
    IKeycloakAdminClient kcAdmin,
    string realm,
    string? excludeUsername = null,
    bool withRoles = true,
    bool tolerateRoleFailures = false)
  {
    var users = await kcAdmin.GetUsersAsync(realm);
    var names = users
      .Select(u => u.UserName)
      .Where(n => !string.IsNullOrWhiteSpace(n)
        && (excludeUsername is null || !string.Equals(n, excludeUsername, StringComparison.Ordinal)))
      .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
      .ToArray();

    var result = new List<RealmUserDto>(names.Length);
    foreach (var name in names)
    {
      if (!withRoles)
      {
        result.Add(new RealmUserDto { Username = name });
        continue;
      }

      IReadOnlyList<string> roles = [];
      bool? isAdmin;
      try
      {
        roles = await RoleNamesAsync(kcAdmin, realm, name);
        isAdmin = IsAdmin(roles);
      }
      catch (Exception) when (tolerateRoleFailures)
      {
        // One unreadable user must not blank the whole list; unknown is reported as unknown.
        isAdmin = null;
      }
      result.Add(new RealmUserDto { Username = name, IsAdmin = isAdmin, Roles = roles });
    }
    return result;
  }

  public static async Task<IReadOnlyList<string>> RoleNamesAsync(
    IKeycloakAdminClient kcAdmin, string realm, string username)
  {
    var held = await kcAdmin.GetUserRolesAsync(realm, username);
    return held
      .Select(r => r.Name)
      .Where(name => !string.IsNullOrWhiteSpace(name))
      .Select(name => name!)
      .Distinct(StringComparer.Ordinal)
      .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
      .ToArray();
  }

  public static bool IsAdmin(IEnumerable<string> roles) =>
    roles.Any(role => string.Equals(role, RoleConstants.Admin, StringComparison.OrdinalIgnoreCase));

  /// <summary>Roles Keycloak gives every realm and that VMS must never offer for editing.</summary>
  public static bool IsServiceRole(string? name) =>
    name is not null
    && (string.Equals(name, "offline_access", StringComparison.OrdinalIgnoreCase)
      || string.Equals(name, "uma_authorization", StringComparison.OrdinalIgnoreCase)
      || name.StartsWith("default-roles-", StringComparison.OrdinalIgnoreCase));

  public static async Task<IReadOnlyList<string>> AssignableRolesAsync(
    IKeycloakAdminClient kcAdmin, string realm)
  {
    var roles = await kcAdmin.GetRealmRolesAsync(realm);
    return roles
      .Select(r => r.Name)
      .Where(name => !string.IsNullOrWhiteSpace(name) && !IsServiceRole(name))
      .Select(name => name!)
      .Distinct(StringComparer.Ordinal)
      .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
      .ToArray();
  }
}
