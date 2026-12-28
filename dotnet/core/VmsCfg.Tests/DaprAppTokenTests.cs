using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using VmsLog;

namespace VmsCfg.Tests;

public sealed class DaprAppTokenTests
{
  private const string Token = "app-token-1";
  private const string Header = "dapr-api-token";

  [Fact]
  public async Task Middleware_rejects_missing_and_wrong_tokens_and_accepts_the_exact_one()
  {
    var previous = Environment.GetEnvironmentVariable("APP_API_TOKEN");
    try
    {
      Environment.SetEnvironmentVariable("APP_API_TOKEN", Token);
      var reached = false;
      var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
      app.UseVmsDaprAppToken();
      app.Run(_ => { reached = true; return Task.CompletedTask; });
      var pipeline = app.Build();

      var missing = new DefaultHttpContext();
      await pipeline(missing);
      Assert.Equal(StatusCodes.Status401Unauthorized, missing.Response.StatusCode);
      Assert.False(reached);

      var wrong = new DefaultHttpContext();
      wrong.Request.Headers[Header] = Token + "-other";
      await pipeline(wrong);
      Assert.Equal(StatusCodes.Status401Unauthorized, wrong.Response.StatusCode);
      Assert.False(reached);

      var correct = new DefaultHttpContext();
      correct.Request.Headers[Header] = Token;
      await pipeline(correct);
      Assert.True(reached);
      Assert.Equal(StatusCodes.Status200OK, correct.Response.StatusCode);
    }
    finally
    {
      Environment.SetEnvironmentVariable("APP_API_TOKEN", previous);
    }
  }

  [Fact]
  public async Task Middleware_is_a_noop_when_the_app_token_is_not_configured()
  {
    var previous = Environment.GetEnvironmentVariable("APP_API_TOKEN");
    try
    {
      Environment.SetEnvironmentVariable("APP_API_TOKEN", null);
      var reached = false;
      var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
      app.UseVmsDaprAppToken();
      app.Run(_ => { reached = true; return Task.CompletedTask; });
      var pipeline = app.Build();
      await pipeline(new DefaultHttpContext());
      Assert.True(reached);
      Assert.True(DaprAppToken.IsValid("anything", null));
      Assert.False(DaprAppToken.IsValid(null, Token));
      Assert.True(DaprAppToken.IsValid(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(Token)), Token));
    }
    finally
    {
      Environment.SetEnvironmentVariable("APP_API_TOKEN", previous);
    }
  }
}
