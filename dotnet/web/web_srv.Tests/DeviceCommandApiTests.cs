using System.Text.Json;
using System.Text.Json.Nodes;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// The command API's wire shape: the browser sends its parameters and the attempt id, and the answer
// echoes the id so a client can pair it with the request it made.
public class DeviceCommandApiTests
{
  private const string RequestId = "request-1";
  private const string RequestIdProperty = "requestId";

  [Fact]
  public void TheCommandRequestBindsParamsAndRequestId()
  {
    var json = $$"""
      {
        "params": { "value": 10 },
        "{{RequestIdProperty}}": "{{RequestId}}"
      }
      """;

    var request = JsonSerializer.Deserialize<DeviceCommandRequest>(
      json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    Assert.NotNull(request);
    Assert.Equal(RequestId, request.RequestId);
    Assert.Equal(10, request.Params!["value"]!.GetValue<int>());
  }

  [Fact]
  public void TheCommandResultCarriesTheAttemptIdentity()
  {
    var dto = new DeviceCommandResultDto
    {
      Accepted = true,
      Result = new JsonObject { ["pong"] = true },
      RequestId = RequestId,
    };

    var json = JsonSerializer.SerializeToElement(
      dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    var keys = json.EnumerateObject().Select(property => property.Name).ToArray();

    Assert.Contains("accepted", keys);
    Assert.Contains("result", keys);
    Assert.Contains("error", keys);
    Assert.Contains(RequestIdProperty, keys);
    Assert.Equal(RequestId, json.GetProperty(RequestIdProperty).GetString());
    Assert.True(json.GetProperty("result").GetProperty("pong").GetBoolean());
  }
}
