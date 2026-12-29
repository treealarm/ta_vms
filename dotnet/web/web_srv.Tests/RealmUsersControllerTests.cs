using System.Net;
using System.Reflection;
using System.Security.Claims;
using Flurl.Http;
using Keycloak.Net.Core.Models.Root;
using Keycloak.Net.Models.RealmsAdmin;
using Keycloak.Net.Models.Roles;
using Keycloak.Net.Models.Users;
using KeycloakAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using web_srv.Authentication;
using web_srv.Controllers;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// Accounts of the current realm from the administrator's page: validation, role replacement that
// keeps service roles, self and last-administrator protection, and honest Keycloak errors.
[Collection("WebApiHost")]
public class RealmUsersControllerTests : IDisposable
{
  private const string Realm = "realm";
  private const string AdminName = "admin";
  private const string SecondAdminName = "admin-two";
  private const string UserName = "operator-one";
  private const string NewUserName = "operator-new";
  private const string UnknownRole = "ghost-role";
  private const string AdminRole = "admin";
  private const string UserRole = "user";
  private const string OperatorRole = "operator";
  private const string OfflineAccess = "offline_access";
  private const string UmaAuthorization = "uma_authorization";
  private const string DefaultRoles = "default-roles-realm";
  private const string ValidPassword = "correct-horse-battery";
  private const string NewPassword = "another-valid-password";
  private const string KeycloakUrlVariable = "KEYCLOAK_URL";
  private const string KeycloakTestUrl = "http://keycloak.test";
  private const string KeycloakClientId = "web";

  private const string SelfCode = "self";
  private const string LastAdminCode = "last_admin";
  private const string UserExistsCode = "user_exists";
  private const string UnknownRoleCode = "unknown_role";
  private const string ServiceRoleCode = "role_not_assignable";
  private const string KeycloakCode = "keycloak";
  private const string UnavailableCode = "identity_provider_unavailable";

  private readonly string? _previousRealm = Environment.GetEnvironmentVariable("KEYCLOAK_REALM_NAME");
  private readonly string? _previousClientId = Environment.GetEnvironmentVariable("KEYCLOAK_CLIENT_ID");

  public RealmUsersControllerTests()
  {
    Environment.SetEnvironmentVariable("KEYCLOAK_REALM_NAME", Realm);
    Environment.SetEnvironmentVariable("KEYCLOAK_CLIENT_ID", KeycloakClientId);
  }

  public void Dispose()
  {
    Environment.SetEnvironmentVariable("KEYCLOAK_REALM_NAME", _previousRealm);
    Environment.SetEnvironmentVariable("KEYCLOAK_CLIENT_ID", _previousClientId);
  }

  [Fact]
  public async Task CreatingAUserAssignsTheSelectedRolesAndTheDefaultUserRole()
  {
    var kc = new FakeKeycloak();
    var controller = Controller(kc);

    var result = await controller.CreateUser(Request(NewUserName, ValidPassword, OperatorRole));

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.True(kc.HasUser(NewUserName));
    Assert.Equal([OperatorRole, UserRole], kc.LastAssignedRoles);
  }

  [Fact]
  public async Task CreatingAnAdminDoesNotAddTheDefaultUserRole()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, AdminRole));

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.Equal([AdminRole], kc.LastAssignedRoles);
  }

  [Fact]
  public async Task CreatingAnExistingUserIsAConflict()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(NewUserName, UserRole);

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UserRole));

    AssertError(result, StatusCodes.Status409Conflict, UserExistsCode);
    Assert.Equal(0, kc.CreateCalls);
  }

  [Fact]
  public async Task CreatingAUserThatAppearedAfterTheDuplicateCheckIsAConflict()
  {
    var kc = new FakeKeycloak { ConcurrentCreate = true };

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UserRole));

    AssertError(result, StatusCodes.Status409Conflict, UserExistsCode);
    Assert.Equal(1, kc.CreateCalls);
    Assert.Equal(0, kc.DeleteCalls);
    Assert.True(kc.HasUser(NewUserName));
  }

  [Fact]
  public async Task CreatingAUserWithAnEmptyPasswordIsRefused()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).CreateUser(Request(NewUserName, "", UserRole));

    AssertError(result, StatusCodes.Status400BadRequest, "password_required");
    Assert.Equal(0, kc.CreateCalls);
  }

  [Fact]
  public async Task CreatingAUserWithAShortPasswordIsAllowed()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).CreateUser(Request(NewUserName, "x", UserRole));

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.True(kc.HasUser(NewUserName));
  }

  [Fact]
  public async Task CreatingAUserWithAnUnknownRoleIsRefused()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UnknownRole));

    AssertError(result, StatusCodes.Status400BadRequest, UnknownRoleCode);
    Assert.Equal(0, kc.CreateCalls);
  }

  [Fact]
  public async Task CreatingAUserWithAServiceRoleIsRefused()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, OfflineAccess));

    AssertError(result, StatusCodes.Status400BadRequest, ServiceRoleCode);
    Assert.Equal(0, kc.CreateCalls);
  }

  [Fact]
  public async Task RoleAssignmentRefusalRemovesTheCreatedUser()
  {
    var kc = new FakeKeycloak { AssignResult = false };

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UserRole));

    AssertError(result, StatusCodes.Status502BadGateway, "roles_not_assigned");
    Assert.False(kc.HasUser(NewUserName));
  }

  [Fact]
  public async Task RoleAssignmentErrorRemovesTheCreatedUser()
  {
    var kc = new FakeKeycloak { AssignRolesException = await KeycloakHttpFailureAsync() };

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UserRole));

    AssertError(result, StatusCodes.Status502BadGateway, "roles_not_assigned");
    Assert.False(kc.HasUser(NewUserName));
  }

  [Fact]
  public async Task FailedCompensationReportsAPartiallyCreatedUser()
  {
    var kc = new FakeKeycloak { AssignResult = false, DeleteResult = false };

    var result = await Controller(kc).CreateUser(Request(NewUserName, ValidPassword, UserRole));

    AssertError(result, StatusCodes.Status502BadGateway, "user_partially_created");
    Assert.True(kc.HasUser(NewUserName));
  }

  [Fact]
  public async Task DeletingAUserRemovesIt()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).DeleteUser(UserName);

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.False(kc.HasUser(UserName));
  }

  [Fact]
  public async Task DeletingAnUnknownUserIsNotFound()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).DeleteUser(UserName);

    AssertError(result, StatusCodes.Status404NotFound, "not_found");
    Assert.Equal(0, kc.DeleteCalls);
  }

  [Fact]
  public async Task DeletingOneselfIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);

    var result = await Controller(kc, AdminName).DeleteUser(AdminName);

    AssertError(result, StatusCodes.Status400BadRequest, SelfCode);
    Assert.True(kc.HasUser(AdminName));
  }

  [Fact]
  public async Task DeletingTheLastAdministratorIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    // The caller still holds an admin token issued before the role was taken away in Keycloak.
    kc.AddUser(SecondAdminName, UserRole);

    var result = await Controller(kc, SecondAdminName).DeleteUser(AdminName);

    AssertError(result, StatusCodes.Status400BadRequest, LastAdminCode);
    Assert.True(kc.HasUser(AdminName));
  }

  [Fact]
  public async Task DeletingAnAdminWhenAnotherAdminRemainsSucceeds()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    kc.AddUser(SecondAdminName, AdminRole);

    var result = await Controller(kc, AdminName).DeleteUser(SecondAdminName);

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.False(kc.HasUser(SecondAdminName));
  }

  [Fact]
  public async Task ARefusedDeleteAfterThePreCheckIsABadGateway()
  {
    var kc = new FakeKeycloak { DeleteResult = false };
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).DeleteUser(UserName);

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task AnUnreachableKeycloakDuringDeleteIs503()
  {
    var kc = new FakeKeycloak { DeleteUserException = await KeycloakUnavailableAsync() };
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).DeleteUser(UserName);

    AssertError(result, StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    Assert.True(kc.HasUser(UserName));
  }

  [Fact]
  public async Task AKeycloakHttpErrorDuringDeleteIs502()
  {
    var kc = new FakeKeycloak { DeleteUserException = await KeycloakHttpFailureAsync() };
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).DeleteUser(UserName);

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
    Assert.True(kc.HasUser(UserName));
  }

  [Fact]
  public async Task ResettingAPasswordCallsKeycloak()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).ResetPassword(
      UserName, new ResetRealmUserPasswordRequest { Password = ValidPassword });

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.Equal(ValidPassword, kc.Passwords[UserName]);
  }

  [Fact]
  public async Task ResettingThePasswordOfAnUnknownUserIsNotFound()
  {
    var kc = new FakeKeycloak();

    var result = await Controller(kc).ResetPassword(
      UserName, new ResetRealmUserPasswordRequest { Password = ValidPassword });

    AssertError(result, StatusCodes.Status404NotFound, "not_found");
  }

  [Fact]
  public async Task ResettingOnesOwnPasswordThroughTheAdminPageIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);

    var result = await Controller(kc, AdminName).ResetPassword(
      AdminName, new ResetRealmUserPasswordRequest { Password = ValidPassword });

    AssertError(result, StatusCodes.Status400BadRequest, SelfCode);
    Assert.Equal(0, kc.SetPasswordCalls);
  }

  [Fact]
  public async Task ResettingAPasswordToEmptyIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).ResetPassword(
      UserName, new ResetRealmUserPasswordRequest { Password = "" });

    AssertError(result, StatusCodes.Status400BadRequest, "password_required");
    Assert.Equal(0, kc.SetPasswordCalls);
  }

  [Fact]
  public async Task ReplacingRolesKeepsServiceRoles()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, OfflineAccess, UmaAuthorization, DefaultRoles, UserRole);

    var result = await Controller(kc).SetRoles(
      UserName, new SetRealmUserRolesRequest { Roles = [OperatorRole] });

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.Equal(
      [DefaultRoles, OfflineAccess, OperatorRole, UmaAuthorization],
      kc.RolesOf(UserName).OrderBy(role => role, StringComparer.Ordinal));
  }

  [Fact]
  public async Task ReplacingRolesWithAnUnknownRoleIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).SetRoles(
      UserName, new SetRealmUserRolesRequest { Roles = [UnknownRole] });

    AssertError(result, StatusCodes.Status400BadRequest, UnknownRoleCode);
    Assert.Empty(kc.AssignedRoleSets);
  }

  [Fact]
  public async Task ReplacingRolesWithAServiceRoleIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).SetRoles(
      UserName, new SetRealmUserRolesRequest { Roles = [OfflineAccess] });

    AssertError(result, StatusCodes.Status400BadRequest, ServiceRoleCode);
    Assert.Empty(kc.AssignedRoleSets);
  }

  [Fact]
  public async Task RemovingOnesOwnAdminRoleIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    kc.AddUser(SecondAdminName, AdminRole);

    var result = await Controller(kc, AdminName).SetRoles(
      AdminName, new SetRealmUserRolesRequest { Roles = [UserRole] });

    AssertError(result, StatusCodes.Status400BadRequest, SelfCode);
    Assert.Empty(kc.AssignedRoleSets);
  }

  [Fact]
  public async Task RemovingAdminFromTheLastAdministratorIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    // The caller's token still says admin after the role was removed in Keycloak.
    kc.AddUser(SecondAdminName, UserRole);

    var result = await Controller(kc, SecondAdminName).SetRoles(
      AdminName, new SetRealmUserRolesRequest { Roles = [UserRole] });

    AssertError(result, StatusCodes.Status400BadRequest, LastAdminCode);
    Assert.Empty(kc.AssignedRoleSets);
  }

  [Fact]
  public async Task GrantingAdminToAnotherUserSucceeds()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc, AdminName).SetRoles(
      UserName, new SetRealmUserRolesRequest { Roles = [AdminRole, OperatorRole] });

    Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
    Assert.Equal([AdminRole, OperatorRole], kc.RolesOf(UserName).OrderBy(role => role, StringComparer.Ordinal));
  }

  [Fact]
  public async Task ARefusedRoleReplacementIsABadGateway()
  {
    var kc = new FakeKeycloak { AssignResult = false };
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc).SetRoles(
      UserName, new SetRealmUserRolesRequest { Roles = [OperatorRole] });

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task ListingUsersIncludesSelfWithRoles()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole, OfflineAccess);
    kc.AddUser(UserName, UserRole);

    var result = await Controller(kc, AdminName).ListUsers();

    var ok = Assert.IsType<OkObjectResult>(result);
    var users = Assert.IsAssignableFrom<IEnumerable<RealmUserDto>>(ok.Value).ToDictionary(u => u.Username);
    Assert.Equal([AdminName, UserName], users.Keys.OrderBy(name => name, StringComparer.Ordinal));
    Assert.True(users[AdminName].IsAdmin);
    Assert.False(users[UserName].IsAdmin);
    Assert.Contains(AdminRole, users[AdminName].Roles);
    Assert.Equal([UserRole], users[UserName].Roles);
  }

  [Fact]
  public async Task ListingRolesHidesServiceRoles()
  {
    var kc = new FakeKeycloak
    {
      RealmRoleNames = [UserRole, OperatorRole, AdminRole, OfflineAccess, UmaAuthorization, DefaultRoles],
    };

    var result = await Controller(kc).ListRoles();

    var ok = Assert.IsType<OkObjectResult>(result);
    Assert.Equal(
      [AdminRole, OperatorRole, UserRole],
      Assert.IsAssignableFrom<IEnumerable<string>>(ok.Value));
  }

  [Fact]
  public async Task AnUnreachableKeycloakIs503()
  {
    var kc = new FakeKeycloak { GetUsersException = await KeycloakUnavailableAsync() };

    var result = await Controller(kc).ListUsers();

    AssertError(result, StatusCodes.Status503ServiceUnavailable, UnavailableCode);
  }

  [Fact]
  public async Task AKeycloakHttpErrorIs502()
  {
    var kc = new FakeKeycloak { GetUsersException = await KeycloakHttpFailureAsync() };

    var result = await Controller(kc).ListUsers();

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task AUserRoleReadErrorFailsTheAdminList()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);
    kc.RoleReadErrors[UserName] = await KeycloakHttpFailureAsync();

    var result = await Controller(kc).ListUsers();

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task AdminEndpointsAnswer503WithoutKeycloak()
  {
    var controller = Controller(null);

    AssertError(await controller.ListUsers(), StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    AssertError(await controller.ListRoles(), StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    AssertError(
      await controller.CreateUser(Request(NewUserName, ValidPassword, UserRole)),
      StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    AssertError(
      await controller.DeleteUser(UserName),
      StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    AssertError(
      await controller.ResetPassword(UserName, new ResetRealmUserPasswordRequest { Password = ValidPassword }),
      StatusCodes.Status503ServiceUnavailable, UnavailableCode);
    AssertError(
      await controller.SetRoles(UserName, new SetRealmUserRolesRequest { Roles = [UserRole] }),
      StatusCodes.Status503ServiceUnavailable, UnavailableCode);
  }

  [Fact]
  public void TheAdminAndChangePasswordEndpointsCarryTheAdminPolicy()
  {
    Assert.Equal(
      AuthPolicies.AdminOnly,
      typeof(RealmUsersController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
    Assert.Equal(
      AuthPolicies.AdminOnly,
      typeof(AuthController).GetMethod(nameof(AuthController.ChangePassword))!
        .GetCustomAttribute<AuthorizeAttribute>()?.Policy);
  }

  [Fact]
  public async Task AnOrdinaryUserIsRefusedTheAdminPolicy()
  {
    var previous = Environment.GetEnvironmentVariable(KeycloakUrlVariable);
    Environment.SetEnvironmentVariable(KeycloakUrlVariable, KeycloakTestUrl);
    try
    {
      var ordinary = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, UserName), new Claim(ClaimTypes.Role, UserRole)], "test"));
      var denied = new AuthorizationHandlerContext([new AdminRoleRequirement()], ordinary, resource: null);
      await ((IAuthorizationHandler)new AdminRoleAuthorizationHandler()).HandleAsync(denied);
      Assert.False(denied.HasSucceeded);

      var administrator = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, AdminName), new Claim(ClaimTypes.Role, AdminRole)], "test"));
      var allowed = new AuthorizationHandlerContext([new AdminRoleRequirement()], administrator, resource: null);
      await ((IAuthorizationHandler)new AdminRoleAuthorizationHandler()).HandleAsync(allowed);
      Assert.True(allowed.HasSucceeded);
    }
    finally
    {
      Environment.SetEnvironmentVariable(KeycloakUrlVariable, previous);
    }
  }

  [Fact]
  public async Task ChangingThePasswordReturnsTokensForTheNewPassword()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    kc.Passwords[AdminName] = ValidPassword;
    kc.TokenHandler = (_, password) => Task.FromResult(new Token { AccessToken = password });

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    var ok = Assert.IsType<OkObjectResult>(result);
    Assert.Equal(NewPassword, Assert.IsType<Token>(ok.Value).AccessToken);
    Assert.Equal(NewPassword, kc.Passwords[AdminName]);
  }

  [Fact]
  public async Task ChangingThePasswordWithAWrongCurrentPasswordIsRefused()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    var wrong = await KeycloakHttpFailureAsync(HttpStatusCode.BadRequest);
    kc.TokenHandler = (_, _) => Task.FromException<Token>(wrong);

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    AssertError(result, StatusCodes.Status400BadRequest, "wrong_current_password");
    Assert.Equal(0, kc.SetPasswordCalls);
  }

  [Fact]
  public async Task ChangingThePasswordWhenKeycloakRejectsTheSetIs502()
  {
    var kc = new FakeKeycloak { SetPasswordException = await KeycloakHttpFailureAsync() };
    kc.AddUser(AdminName, AdminRole);
    kc.TokenHandler = (_, _) => Task.FromResult(new Token { AccessToken = "tok" });

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task ChangingThePasswordWhenKeycloakIsUnreachableAtSetIs503()
  {
    var kc = new FakeKeycloak { SetPasswordException = await KeycloakUnavailableAsync() };
    kc.AddUser(AdminName, AdminRole);
    kc.TokenHandler = (_, _) => Task.FromResult(new Token { AccessToken = "tok" });

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    AssertError(result, StatusCodes.Status503ServiceUnavailable, UnavailableCode);
  }

  [Fact]
  public async Task ChangingThePasswordRefusedByKeycloakIs502()
  {
    var kc = new FakeKeycloak { SetPasswordResult = false };
    kc.AddUser(AdminName, AdminRole);
    kc.TokenHandler = (_, _) => Task.FromResult(new Token { AccessToken = "tok" });

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    AssertError(result, StatusCodes.Status502BadGateway, KeycloakCode);
  }

  [Fact]
  public async Task ANewTokenFailureAfterThePasswordChangedAsksToSignInAgain()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(AdminName, AdminRole);
    var unavailable = await KeycloakUnavailableAsync();
    kc.TokenHandler = (_, password) => password == ValidPassword
      ? Task.FromResult(new Token { AccessToken = "current" })
      : Task.FromException<Token>(unavailable);

    var result = await AuthApi(kc).ChangePassword(
      new ChangePasswordDto { CurrentPassword = ValidPassword, NewPassword = NewPassword });

    AssertError(result, StatusCodes.Status503ServiceUnavailable, "password_changed_relogin");
    Assert.Equal(NewPassword, kc.Passwords[AdminName]);
  }

  [Fact]
  public async Task TheUserDropdownListStaysForgiving()
  {
    var kc = new FakeKeycloak();
    kc.AddUser(UserName, UserRole);
    kc.RoleReadErrors[UserName] = await KeycloakUnavailableAsync();

    var ok = Assert.IsType<OkObjectResult>(
      await AuthApi(kc).Users(includeSelf: false, withRoles: true));
    var user = Assert.Single(Assert.IsAssignableFrom<IEnumerable<RealmUserDto>>(ok.Value));
    Assert.Equal(UserName, user.Username);
    Assert.Null(user.IsAdmin);

    kc.GetUsersException = await KeycloakUnavailableAsync();
    var empty = Assert.IsType<OkObjectResult>(
      await AuthApi(kc).Users(includeSelf: false, withRoles: true));
    Assert.Empty(Assert.IsAssignableFrom<IEnumerable<RealmUserDto>>(empty.Value));
  }

  private static CreateRealmUserRequest Request(string username, string password, params string[] roles) => new()
  {
    Username = username,
    Password = password,
    Roles = [.. roles],
  };

  private static RealmUsersController Controller(FakeKeycloak? kc, string caller = AdminName)
  {
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, caller)], "test");
    return new RealmUsersController(NullLogger<RealmUsersController>.Instance, kc)
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
      },
    };
  }

  private static AuthController AuthApi(FakeKeycloak kc)
  {
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, AdminName)], "test");
    return new AuthController(kc)
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
      },
    };
  }

  private static int StatusOf(IActionResult result) => result switch
  {
    ObjectResult objectResult => objectResult.StatusCode ?? StatusCodes.Status200OK,
    StatusCodeResult statusResult => statusResult.StatusCode,
    _ => throw new InvalidOperationException($"Unexpected result {result.GetType().Name}"),
  };

  private static string? ErrorCode(IActionResult result)
  {
    var value = (result as ObjectResult)?.Value;
    return value?.GetType().GetProperty("code")?.GetValue(value) as string;
  }

  private static void AssertError(IActionResult result, int status, string code)
  {
    Assert.Equal(status, StatusOf(result));
    Assert.Equal(code, ErrorCode(result));
    var value = (result as ObjectResult)?.Value;
    Assert.IsType<string>(value?.GetType().GetProperty("error")?.GetValue(value));
  }

  private static async Task<Exception> KeycloakHttpFailureAsync(HttpStatusCode status = HttpStatusCode.BadGateway)
  {
    try
    {
      await new FlurlClient(new HttpClient(new StatusHandler(status))).Request(KeycloakTestUrl).GetAsync();
    }
    catch (FlurlHttpException ex)
    {
      return ex;
    }
    throw new InvalidOperationException("expected a Keycloak HTTP failure");
  }

  private static async Task<Exception> KeycloakUnavailableAsync()
  {
    try
    {
      await new FlurlClient(new HttpClient(new UnavailableHandler())).Request(KeycloakTestUrl).GetAsync();
    }
    catch (Exception ex)
    {
      return ex;
    }
    throw new InvalidOperationException("expected a connection failure");
  }

  private sealed class StatusHandler(HttpStatusCode status = HttpStatusCode.BadGateway) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request });
  }

  private sealed class UnavailableHandler : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request, CancellationToken cancellationToken) =>
      throw new HttpRequestException("connection refused");
  }

  private sealed class FakeKeycloak : IKeycloakAdminClient
  {
    private readonly List<string> _users = [];
    private readonly Dictionary<string, List<string>> _roles = new(StringComparer.OrdinalIgnoreCase);

    public string[] RealmRoleNames { get; set; } =
      [AdminRole, UserRole, OperatorRole, OfflineAccess, UmaAuthorization, DefaultRoles];

    public bool CreateResult { get; set; } = true;
    public bool ConcurrentCreate { get; set; }
    public Func<string, string, Task<Token>>? TokenHandler { get; set; }
    public bool AssignResult { get; set; } = true;
    public bool DeleteResult { get; set; } = true;
    public bool SetPasswordResult { get; set; } = true;

    public Exception? GetUsersException { get; set; }
    public Exception? AssignRolesException { get; set; }
    public Exception? DeleteUserException { get; set; }
    public Exception? SetPasswordException { get; set; }

    public Dictionary<string, Exception> RoleReadErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int CreateCalls { get; private set; }
    public int DeleteCalls { get; private set; }
    public int SetPasswordCalls { get; private set; }
    public IReadOnlyList<string> LastAssignedRoles { get; private set; } = [];
    public List<IReadOnlyList<string>> AssignedRoleSets { get; } = [];
    public Dictionary<string, string> Passwords { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void AddUser(string username, params string[] roles)
    {
      if (!HasUser(username)) _users.Add(username);
      _roles[username] = [.. roles];
    }

    public bool HasUser(string username) =>
      _users.Any(name => string.Equals(name, username, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> RolesOf(string username) =>
      _roles.TryGetValue(username, out var roles) ? roles : [];

    public Task<bool> IsRealmExistAsync(string realmName) => Task.FromResult(false);

    public Task<bool> CreateRealmAsync(string realmName, string clientId) => Task.FromResult(false);

    public Task<bool> DeleteRealmAsync(string realmName) => Task.FromResult(false);

    public Task<bool> AddRealmToCustomerAsync(
      string realmName, string customerUserName, string customerRealmName) => Task.FromResult(false);

    public Task<bool> RemoveRealmFromCustomerAsync(
      string realmName, string customerUserName, string customerRealmName) => Task.FromResult(false);

    public Task<CreateUserResult> CreateUserAsync(
      string realmName, string username, string password, string email)
    {
      CreateCalls++;
      if (ConcurrentCreate)
      {
        AddUser(username);
        return Task.FromResult(CreateUserResult.AlreadyExists);
      }
      if (HasUser(username)) return Task.FromResult(CreateUserResult.AlreadyExists);
      if (!CreateResult) return Task.FromResult(CreateUserResult.Failed);
      AddUser(username);
      return Task.FromResult(CreateUserResult.Created);
    }

    public Task<bool> CreateRoleAsync(string realmName, string roleName) => Task.FromResult(false);

    public Task<bool> AssignRolesToUserAsync(
      string realmName, string username, IEnumerable<Role> roles)
    {
      var names = roles.Select(role => role.Name).ToArray();
      AssignedRoleSets.Add(names);
      LastAssignedRoles = names;
      if (AssignRolesException is not null) return Task.FromException<bool>(AssignRolesException);
      if (!AssignResult || !HasUser(username)) return Task.FromResult(false);
      var stored = _users.First(name => string.Equals(name, username, StringComparison.OrdinalIgnoreCase));
      _roles[stored] = [.. names];
      return Task.FromResult(true);
    }

    public Task<IEnumerable<User>> GetUsersAsync(string realmName)
    {
      if (GetUsersException is not null) return Task.FromException<IEnumerable<User>>(GetUsersException);
      return Task.FromResult<IEnumerable<User>>(_users.Select(name => new User { UserName = name }));
    }

    public Task<IEnumerable<Role>> GetUserRolesAsync(string realmName, string userName)
    {
      if (RoleReadErrors.TryGetValue(userName, out var error))
        return Task.FromException<IEnumerable<Role>>(error);
      if (!HasUser(userName)) return Task.FromResult(Enumerable.Empty<Role>());
      return Task.FromResult(RolesOf(userName).Select(name => new Role { Name = name }).AsEnumerable());
    }

    public Task<bool> DeleteUserAsync(string realmName, string userName)
    {
      DeleteCalls++;
      if (DeleteUserException is not null) return Task.FromException<bool>(DeleteUserException);
      if (!DeleteResult || !HasUser(userName)) return Task.FromResult(false);
      var stored = _users.First(name => string.Equals(name, userName, StringComparison.OrdinalIgnoreCase));
      _users.Remove(stored);
      _roles.Remove(stored);
      return Task.FromResult(true);
    }

    public Task<bool> SetPasswordAsync(string realmName, string userName, string password)
    {
      SetPasswordCalls++;
      if (SetPasswordException is not null) return Task.FromException<bool>(SetPasswordException);
      if (!SetPasswordResult || !HasUser(userName)) return Task.FromResult(false);
      var stored = _users.First(name => string.Equals(name, userName, StringComparison.OrdinalIgnoreCase));
      Passwords[stored] = password;
      return Task.FromResult(true);
    }

    public Task<bool> RemoveRealmRoleFromUserAsync(string realmName, string userName, string roleName) =>
      Task.FromResult(false);

    public Task<RsaSecurityKey?> GetRealmPublicKeyAsync(string realm, string? kid = null) =>
      Task.FromResult<RsaSecurityKey?>(null);

    public Task<Token> GetTokenAsync(string realm, string clientId, string username, string password) =>
      TokenHandler is not null ? TokenHandler(username, password) : throw new NotSupportedException();

    public bool IsTokenValid(string token) => false;

    public Task<IEnumerable<ComponentEx>?> GetRealmComponents(string realm) =>
      Task.FromResult<IEnumerable<ComponentEx>?>(null);

    public Task<Realm?> GetRealmAsync(string realmName) => Task.FromResult<Realm?>(null);

    public Task<IEnumerable<Role>> GetRealmRolesAsync(string realmName) =>
      Task.FromResult(RealmRoleNames.Select(name => new Role { Name = name }).AsEnumerable());

    public Task<bool> EnableRealmUnmanagetAttribute(string realm) => Task.FromResult(false);

    public Task<Token?> RefreshAccessToken(string realm, string clientId, string refresh_token) =>
      Task.FromResult<Token?>(null);
  }
}
