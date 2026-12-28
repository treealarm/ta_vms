using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace VmsLog;

/// <summary>
/// App API token protection for callbacks arriving from this service's Dapr sidecar. When
/// APP_API_TOKEN is set, the sidecar sends it as "dapr-api-token" and every request to an
/// application endpoint must carry exactly that value; when it is unset (existing dev/legacy
/// runs), the middleware is a no-op so the working layout keeps starting unchanged.
/// </summary>
public static class DaprAppToken
{
  public const string HeaderName = "dapr-api-token";

  public static string? Current
  {
    get
    {
      var value = Environment.GetEnvironmentVariable("APP_API_TOKEN");
      return string.IsNullOrWhiteSpace(value) ? null : value;
    }
  }

  public static bool IsValid(string? presented, string? expected)
  {
    if (string.IsNullOrEmpty(expected)) return true;
    if (string.IsNullOrEmpty(presented)) return false;
    var left = Encoding.UTF8.GetBytes(presented);
    var right = Encoding.UTF8.GetBytes(expected);
    return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
  }

  public static IApplicationBuilder UseVmsDaprAppToken(this IApplicationBuilder app)
  {
    var expected = Current;
    if (expected is null) return app;
    return app.Use(async (context, next) =>
    {
      var values = context.Request.Headers[HeaderName];
      if (values.Count == 1 && IsValid(values[0], expected))
      {
        await next();
        return;
      }
      context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    });
  }
}
