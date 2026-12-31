using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapr.Client;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Vms.Cfg;
using web_srv;
using web_srv.Authentication;
using web_srv.Controllers;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// The registry API and the shape the browser sees: the manifest-driven configuration is a plain
// JSON object, the instance assignment never leaves the deployment, and a lost concurrency race is
// a conflict rather than a broken gateway.
public class DeviceApiTests
{
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string Kind = "fire_panel";
  private const string Integration = "bacnet";
  private const string DeviceName = "fire panel";
  private const string AppIdProperty = "appId";
  private const string InstanceAppId = "bacnet-a";

  private static DevicesController Controller() => new(
    new CfgService.CfgServiceClient(DaprClient.CreateInvocationInvoker("vmscfg")),
    new Vms.Map.MapService.MapServiceClient(DaprClient.CreateInvocationInvoker("vmsmap")));

  private static JsonObject Config() => new()
  {
    ["network_key"] = "bench",
    ["device_instance"] = 1002,
    ["host"] = "127.0.0.1",
    ["port"] = 47808,
    ["tags"] = new JsonArray("ground floor", "north"),
    ["commissioned"] = true,
  };

  [Fact]
  public void TheConfigurationSurvivesTheStructConversion()
  {
    var original = Config();

    var roundTripped = StructJson.ToJson(StructJson.ToStruct(original));

    Assert.True(JsonNode.DeepEquals(original, roundTripped));
  }

  [Fact]
  public void TheDeviceDtoCarriesItsInstanceAssignment()
  {
    // D4 kept the instance internal; the device tree made it the row's second level, so the
    // summary now states it.
    var json = JsonSerializer.SerializeToElement(new DeviceDetailDto
    {
      Id = DeviceId,
      Kind = Kind,
      Integration = Integration,
      Name = DeviceName,
      Enabled = true,
      Generation = Guid.NewGuid().ToString(),
      ConfigRevision = 3,
      InstanceAppId = InstanceAppId,
      Config = Config(),
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    var keys = json.EnumerateObject().Select(property => property.Name).ToArray();
    Assert.Contains("configRevision", keys);
    Assert.Contains("config", keys);
    Assert.Contains("instanceAppId", keys);
    Assert.Equal(InstanceAppId, json.GetProperty("instanceAppId").GetString());
    Assert.DoesNotContain(AppIdProperty, keys);
  }

  [Fact]
  public void TheInstanceListCarriesAppIdForTheAssignmentChoice()
  {
    var json = JsonSerializer.SerializeToElement(new IntegrationInstanceDto
    {
      AppId = "vmstestsensor-a",
      Version = "1.0.0",
      LastSeenAt = DateTime.UtcNow,
      Available = true,
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    var keys = json.EnumerateObject().Select(property => property.Name).ToArray();
    Assert.Contains(AppIdProperty, keys);
    Assert.Contains("version", keys);
    Assert.Contains("lastSeenAt", keys);
    Assert.Contains("available", keys);
  }

  [Fact]
  public void TheCreateRequestBindsTheInstance()
  {
    var json = $$"""
      {
        "kind": "{{Kind}}",
        "integration": "{{Integration}}",
        "name": "{{DeviceName}}",
        "config": {},
        "instanceAppId": "{{InstanceAppId}}"
      }
      """;

    var request = JsonSerializer.Deserialize<DeviceCreateRequest>(
      json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    Assert.NotNull(request);
    Assert.Equal(InstanceAppId, request.InstanceAppId);
  }

  [Fact]
  public async Task AnUpdateWithoutTheExpectedRevisionIsRejected()
  {
    var result = await Controller().Update(DeviceId, new DeviceUpdateRequest(), default);

    Assert.IsType<BadRequestObjectResult>(result);
  }

  [Fact]
  public async Task ACameraIsNotCreatedThroughThisApi()
  {
    var result = await Controller().Create(new DeviceCreateRequest
    {
      Kind = "camera",
      Integration = "onvif",
      Name = "hall",
      Config = new JsonObject(),
    }, default);

    Assert.IsType<BadRequestObjectResult>(result);
  }

  [Fact]
  public async Task ADeviceWithoutAConfigurationIsRejected()
  {
    var result = await Controller().Create(new DeviceCreateRequest
    {
      Kind = Kind,
      Integration = Integration,
      Name = DeviceName,
    }, default);

    Assert.IsType<BadRequestObjectResult>(result);
  }

  [Fact]
  public void TheInstanceCrudIsAdministratorsOnly()
  {
    var controller = typeof(IntegrationsController);

    Assert.Equal(
      AuthPolicies.AdminOnly,
      controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
    Assert.Null(controller.GetCustomAttribute<AllowAnonymousAttribute>());

    var actions = controller
      .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
      .Where(method => method.Name.Contains("Instance", StringComparison.Ordinal));

    Assert.NotEmpty(actions);
    Assert.All(actions, action => Assert.Null(
      action.GetCustomAttribute<AllowAnonymousAttribute>()));
  }

  [Fact]
  public void TheTrashActionsAreAdministratorsOnly()
  {
    var controller = typeof(DevicesController);

    Assert.Equal(
      AuthPolicies.AdminOnly,
      controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

    var actions = controller
      .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
      .Where(method => method.Name is "Trash" or "Restore" or "Purge" or "History"
        or "TrashList" or "ConfirmPurgeCarrier");

    Assert.Equal(6, actions.Count());
    Assert.All(actions, action => Assert.Null(
      action.GetCustomAttribute<AllowAnonymousAttribute>()));
  }

  [Fact]
  public async Task AConfirmedPurgeCarrierNeedsAServerAndADisposition()
  {
    var result = await Controller().ConfirmPurgeCarrier(
      DeviceId, new DevicePurgeCarrierRequest(), default);

    Assert.IsType<BadRequestObjectResult>(result);
  }

  [Fact]
  public void TheTrashedDeviceCarriesItsPurgeBarrier()
  {
    var json = JsonSerializer.SerializeToElement(new TrashedDeviceDto
    {
      Id = DeviceId,
      Kind = "camera",
      Integration = "onvif",
      Name = "Dock",
      Status = "deleting",
      PurgeReady = false,
      PurgeOwners =
      [
        new DevicePurgeOwnerDto
        {
          ServerId = "node-a",
          ExecutorId = "node-a-fs",
          Confirmed = false,
          Retired = true,
          Disposition = "archive_retained",
          ConfirmedBy = "admin",
        },
      ],
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    Assert.False(json.GetProperty("purgeReady").GetBoolean());
    var owner = Assert.Single(json.GetProperty("purgeOwners").EnumerateArray().ToArray());
    Assert.Equal("node-a", owner.GetProperty("serverId").GetString());
    Assert.Equal("node-a-fs", owner.GetProperty("executorId").GetString());
    Assert.True(owner.GetProperty("retired").GetBoolean());
    Assert.Equal("archive_retained", owner.GetProperty("disposition").GetString());
    Assert.Equal("admin", owner.GetProperty("confirmedBy").GetString());
  }

  [Fact]
  public void AnInvalidLifecycleTransitionIsAnHttpConflict()
  {
    var context = new ExceptionContext(
      new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
      [])
    {
      Exception = new RpcException(new Status(
        StatusCode.FailedPrecondition, "device is 'active'; cannot delete it permanently")),
    };

    new RpcExceptionFilter().OnException(context);

    var result = Assert.IsType<ObjectResult>(context.Result);
    Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
    Assert.True(context.ExceptionHandled);
  }

  [Fact]
  public void AConcurrencyConflictIsAnHttpConflict()
  {
    var context = new ExceptionContext(
      new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
      [])
    {
      Exception = new RpcException(new Status(
        StatusCode.Aborted, "device configuration changed; re-read and retry")),
    };

    new RpcExceptionFilter().OnException(context);

    var result = Assert.IsType<ObjectResult>(context.Result);
    Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
    Assert.True(context.ExceptionHandled);
  }
}
