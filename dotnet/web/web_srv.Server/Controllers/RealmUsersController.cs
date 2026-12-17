using Flurl.Http;
using Keycloak.Net.Models.Roles;
using Keycloak.Net.Models.Users;
using KeycloakAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using web_srv.Authentication;
using RoleConstants = web_srv.Authentication.RoleConstants;

namespace web_srv.Controllers;

public class CreateRealmUserRequest
{
  public string Username { get; set; } = "";
  public string Password { get; set; } = "";
  public List<string>? Roles { get; set; }
}

public class ResetRealmUserPasswordRequest
{
  public string Password { get; set; } = "";
}

public class SetRealmUserRolesRequest
{
  public List<string>? Roles { get; set; }
}

/// <summary>
/// Accounts of the current Keycloak realm: the administrator adds, removes, resets passwords and
/// changes role assignments from here. Realms and realm roles themselves are not created or deleted
/// by VMS — they are part of the realm.
/// </summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
[AllowNotReady]
public class RealmUsersController(
  ILogger<RealmUsersController> logger,
  IKeycloakAdminClient? kcAdmin = null) : ControllerBase
{
  private static string RequireEnv(string name) =>
    Environment.GetEnvironmentVariable(name)
      ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

  private static object Error(string code, string message) => new { code, error = message };

  private IActionResult KcNotConfigured() =>
    StatusCode(StatusCodes.Status503ServiceUnavailable,
      Error("identity_provider_unavailable", "Authentication is not enabled on this server"));

  private IActionResult KeycloakFailure(Exception ex, string operation, string? username = null)
  {
    if (username is null)
      logger.LogError(ex, "Keycloak {Operation} failed", operation);
    else
      logger.LogError(ex, "Keycloak {Operation} failed for user '{Username}'", operation, username);

    // A Flurl exception with no status code means the request never got an answer (refused,
    // timed out, DNS); one with a status code is Keycloak refusing the operation itself.
    return ex is FlurlHttpException { StatusCode: not null }
      ? StatusCode(StatusCodes.Status502BadGateway, Error("keycloak", "Keycloak rejected the request"))
      : StatusCode(StatusCodes.Status503ServiceUnavailable,
          Error("identity_provider_unavailable", "Identity provider unavailable"));
  }

  private static User? FindUser(IEnumerable<User> users, string username) =>
    users.FirstOrDefault(u =>
      u.UserName is not null && string.Equals(u.UserName, username, StringComparison.OrdinalIgnoreCase));

  private static IReadOnlyList<string> NormalizeRoles(IEnumerable<string>? roles) =>
    (roles ?? [])
      .Select(role => role.Trim())
      .Where(role => role.Length > 0)
      .Distinct(StringComparer.Ordinal)
      .ToArray();

  private static (string Code, string Error)? ValidateRoles(
    IReadOnlyList<string> roles, IReadOnlyList<string> realmRoles)
  {
    foreach (var role in roles)
    {
      if (RealmUserDirectory.IsServiceRole(role))
        return ("role_not_assignable", $"Role '{role}' is a service role and is managed by Keycloak");
      if (!realmRoles.Contains(role, StringComparer.Ordinal))
        return ("unknown_role", $"Role '{role}' does not exist in the realm");
    }
    return null;
  }

  private static async Task<bool> IsLastAdminAsync(
    IKeycloakAdminClient kcAdmin, string realm, string targetUsername, IEnumerable<User> users)
  {
    foreach (var user in users)
    {
      if (string.IsNullOrWhiteSpace(user.UserName)
        || string.Equals(user.UserName, targetUsername, StringComparison.OrdinalIgnoreCase))
        continue;
      var roles = await RealmUserDirectory.RoleNamesAsync(kcAdmin, realm, user.UserName);
      if (RealmUserDirectory.IsAdmin(roles))
        return false;
    }
    return true;
  }

  [HttpGet("users")]
  public async Task<IActionResult> ListUsers()
  {
    if (kcAdmin is null) return KcNotConfigured();

    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      return Ok(await RealmUserDirectory.ListAsync(kcAdmin, realm));
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "list users");
    }
  }

  [HttpGet("roles")]
  public async Task<IActionResult> ListRoles()
  {
    if (kcAdmin is null) return KcNotConfigured();

    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      return Ok(await RealmUserDirectory.AssignableRolesAsync(kcAdmin, realm));
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "list realm roles");
    }
  }

  [HttpPost("users")]
  public async Task<IActionResult> CreateUser(CreateRealmUserRequest dto)
  {
    if (kcAdmin is null) return KcNotConfigured();

    var username = RealmUserRules.NormalizeUsername(dto.Username);
    if (username.Length == 0)
      return BadRequest(Error("username_required", "A username is required"));
    if (RealmUserRules.PasswordProblem(dto.Password) is { } problem)
      return BadRequest(Error(problem.Code, problem.Error));

    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      // Fast duplicate check for the common case; CreateUserAsync reports a concurrent creation
      // as AlreadyExists too, so compensation never touches an account this request did not make.
      var users = await kcAdmin.GetUsersAsync(realm);
      if (FindUser(users, username) is not null)
        return Conflict(Error("user_exists", $"User '{username}' already exists"));

      var assignable = await RealmUserDirectory.AssignableRolesAsync(kcAdmin, realm);
      var requested = NormalizeRoles(dto.Roles);
      if (ValidateRoles(requested, assignable) is { } roleError)
        return BadRequest(Error(roleError.Code, roleError.Error));

      var roles = new List<string>(requested);
      if (!RealmUserDirectory.IsAdmin(roles))
        roles.Add(RoleConstants.User);
      roles = roles.Distinct(StringComparer.Ordinal).ToList();
      if (ValidateRoles(roles, assignable) is { } defaultRoleError)
        return BadRequest(Error(defaultRoleError.Code, defaultRoleError.Error));

      var created = await kcAdmin.CreateUserAsync(realm, username, dto.Password, string.Empty);
      if (created == CreateUserResult.AlreadyExists)
        return Conflict(Error("user_exists", $"User '{username}' already exists"));
      if (created != CreateUserResult.Created)
      {
        logger.LogError("Keycloak did not create user '{Username}'", username);
        return StatusCode(StatusCodes.Status502BadGateway,
          Error("keycloak", "Keycloak did not create the user"));
      }

      try
      {
        var assigned = await kcAdmin.AssignRolesToUserAsync(realm, username,
          roles.Select(name => new Role { Name = name }));
        if (!assigned)
        {
          logger.LogError("Keycloak did not assign roles {Roles} to user '{Username}'",
            string.Join(", ", roles), username);
          return await CompensateCreatedUserAsync(realm, username);
        }
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "Keycloak failed to assign roles {Roles} to user '{Username}'",
          string.Join(", ", roles), username);
        return await CompensateCreatedUserAsync(realm, username);
      }

      return Ok();
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "create user", username);
    }
  }

  private async Task<IActionResult> CompensateCreatedUserAsync(string realm, string username)
  {
    try
    {
      if (await kcAdmin!.DeleteUserAsync(realm, username))
      {
        return StatusCode(StatusCodes.Status502BadGateway,
          Error("roles_not_assigned",
            "The user was created, but its roles could not be assigned; the new account was removed"));
      }
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to remove user '{Username}' after role assignment failed", username);
    }

    logger.LogError(
      "User '{Username}' was created, but its roles could not be assigned and it could not be removed",
      username);
    return StatusCode(StatusCodes.Status502BadGateway,
      Error("user_partially_created",
        "The user was created, but its roles could not be assigned and the account could not be removed; delete it manually"));
  }

  [HttpDelete("users/{username}")]
  public async Task<IActionResult> DeleteUser(string username)
  {
    if (kcAdmin is null) return KcNotConfigured();

    var name = RealmUserRules.NormalizeUsername(username);
    if (string.Equals(name, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
      return BadRequest(Error("self", "You cannot delete your own account"));

    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      var users = (await kcAdmin.GetUsersAsync(realm)).ToList();
      var user = FindUser(users, name);
      if (user is null)
        return NotFound(Error("not_found", $"User '{name}' does not exist"));

      var roles = await RealmUserDirectory.RoleNamesAsync(kcAdmin, realm, user.UserName!);
      if (RealmUserDirectory.IsAdmin(roles)
        && await IsLastAdminAsync(kcAdmin, realm, user.UserName!, users))
        return BadRequest(Error("last_admin", "Cannot delete the last administrator"));

      if (!await kcAdmin.DeleteUserAsync(realm, user.UserName!))
      {
        logger.LogError("Keycloak did not delete user '{Username}'", user.UserName);
        return StatusCode(StatusCodes.Status502BadGateway,
          Error("keycloak", "Keycloak did not delete the user"));
      }
      return Ok();
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "delete user", name);
    }
  }

  [HttpPost("users/{username}/password")]
  public async Task<IActionResult> ResetPassword(string username, ResetRealmUserPasswordRequest dto)
  {
    if (kcAdmin is null) return KcNotConfigured();

    var name = RealmUserRules.NormalizeUsername(username);
    if (RealmUserRules.PasswordProblem(dto.Password) is { } problem)
      return BadRequest(Error(problem.Code, problem.Error));
    if (string.Equals(name, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
      return BadRequest(Error("self", "Change your own password with Change password"));

    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      var users = await kcAdmin.GetUsersAsync(realm);
      var user = FindUser(users, name);
      if (user is null)
        return NotFound(Error("not_found", $"User '{name}' does not exist"));

      if (!await kcAdmin.SetPasswordAsync(realm, user.UserName!, dto.Password))
      {
        logger.LogError("Keycloak did not set the password of user '{Username}'", user.UserName);
        return StatusCode(StatusCodes.Status502BadGateway,
          Error("keycloak", "Keycloak did not accept the new password"));
      }
      return Ok();
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "reset password", name);
    }
  }

  [HttpPut("users/{username}/roles")]
  public async Task<IActionResult> SetRoles(string username, SetRealmUserRolesRequest dto)
  {
    if (kcAdmin is null) return KcNotConfigured();

    var name = RealmUserRules.NormalizeUsername(username);
    var realm = RequireEnv("KEYCLOAK_REALM_NAME");
    try
    {
      var users = (await kcAdmin.GetUsersAsync(realm)).ToList();
      var user = FindUser(users, name);
      if (user is null)
        return NotFound(Error("not_found", $"User '{name}' does not exist"));

      var requested = NormalizeRoles(dto.Roles);
      var assignable = await RealmUserDirectory.AssignableRolesAsync(kcAdmin, realm);
      if (ValidateRoles(requested, assignable) is { } roleError)
        return BadRequest(Error(roleError.Code, roleError.Error));

      var current = await RealmUserDirectory.RoleNamesAsync(kcAdmin, realm, user.UserName!);
      var currentIsAdmin = RealmUserDirectory.IsAdmin(current);
      var requestedIsAdmin = RealmUserDirectory.IsAdmin(requested);

      if (!requestedIsAdmin
        && string.Equals(user.UserName, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
        return BadRequest(Error("self", "You cannot take away your own administrator role"));

      if (currentIsAdmin && !requestedIsAdmin
        && await IsLastAdminAsync(kcAdmin, realm, user.UserName!, users))
        return BadRequest(Error("last_admin", "Cannot remove the last administrator"));

      // AssignRolesToUserAsync replaces the whole realm mapping set: keep every role that is not
      // offered for editing (service roles, and any role the assignable list does not include).
      var preserved = current.Where(role => !assignable.Contains(role, StringComparer.Ordinal));
      var desired = preserved.Concat(requested).Distinct(StringComparer.Ordinal).ToArray();

      if (!await kcAdmin.AssignRolesToUserAsync(realm, user.UserName!,
        desired.Select(role => new Role { Name = role })))
      {
        logger.LogError("Keycloak did not set roles {Roles} for user '{Username}'",
          string.Join(", ", desired), user.UserName);
        return StatusCode(StatusCodes.Status502BadGateway,
          Error("keycloak", "Keycloak did not update the user's roles"));
      }
      return Ok();
    }
    catch (Exception ex)
    {
      return KeycloakFailure(ex, "set roles", name);
    }
  }
}
