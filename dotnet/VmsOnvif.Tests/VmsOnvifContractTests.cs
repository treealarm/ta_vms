using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnvifLib;
using VmsIntegration.Contracts;
using VmsIntegration.Testing;
using web_srv.Types.Actors;

namespace VmsOnvif.Tests;

public sealed class VmsOnvifContractTests : AdapterContractTests
{
  private const string AdapterAppId = "vmsonvif";

  protected override string IntegrationId => VmsOnvifHost.IntegrationId;
  protected override string AppId => AdapterAppId;

  protected override async Task<AdapterUnderTest> StartAdapterAsync(FakeCfgHost cfg)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton(cfg.Client);
    builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
    builder.Services.AddSingleton<ICameraConnectionSource>(_ => new FakeConnections());
    builder.Services.AddSingleton<IReachabilityReader>(_ => new FakeReachabilityReader());
    builder.Services.AddSingleton<INetworkProbe>(_ => new FakeNetworkProbe());
    builder.Services.AddSingleton<CameraReachabilityProbe>();
    builder.Services.AddSingleton<IDeviceIoPresence>(_ => new FakePresence());
    builder.Services.AddSingleton<DeviceIdentityCache>();
    builder.Services.AddVmsIntegrationRegistration(options =>
    {
      options.IntegrationId = VmsOnvifHost.IntegrationId;
      options.AppId = AdapterAppId;
      options.CfgAppId = "vmscfg";
      options.Version = VmsOnvifHost.Version;
      options.ManifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.yml");
      options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
      options.RegistrationRetryInterval = TimeSpan.FromMilliseconds(20);
    });
    builder.Services.AddSingleton(sp => new CameraIntegrationService(
      sp.GetRequiredService<CameraReachabilityProbe>(),
      sp.GetRequiredService<IDeviceIoPresence>(),
      sp.GetRequiredService<DeviceIdentityCache>(),
      sp.GetRequiredService<VmsIntegrationOptions>(),
      sp.GetRequiredService<TimeProvider>(),
      NullLogger<CameraIntegrationService>.Instance));

    builder.WebHost.ConfigureKestrel(kestrel =>
      kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));

    var app = builder.Build();
    app.MapGrpcService<CameraIntegrationService>();
    return await AdapterUnderTest.StartAsync(app);
  }

  private sealed class FakeConnections : ICameraConnectionSource
  {
    public Task<CameraConnData?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraConnData?>(null);
  }

  private sealed class FakeReachabilityReader : IReachabilityReader
  {
    public Task<bool> AnswersAsync(CameraConnInfo conn, CancellationToken ct) =>
      Task.FromResult(false);
  }

  private sealed class FakeNetworkProbe : INetworkProbe
  {
    public Task<bool> AcceptsConnectionAsync(CameraConnInfo conn, CancellationToken ct) =>
      Task.FromResult(false);
  }

  private sealed class FakePresence : IDeviceIoPresence
  {
    public long ListVersion(string cameraId, DeviceIoKind kind) => 0;

    public Task ReportDevicesAsync(
      string cameraId, DeviceIoKind kind, IReadOnlyList<DeviceDescriptor> devices, long readVersion) =>
      Task.CompletedTask;

    public DeviceIoSnapshot? TryGetSnapshot(string cameraId, DeviceIoKind kind, string token) => null;

    public IReadOnlyList<DeviceDescriptor>? TryGetDevices(string cameraId, DeviceIoKind kind) => null;

    public Task EnsureWatchingAsync(string cameraId) => Task.CompletedTask;

    public Task RecordSettingsAsync(string cameraId, DeviceIoKind kind, DeviceDescriptor device) =>
      Task.CompletedTask;

    public Task ForgetCamerasNotIn(IReadOnlySet<string> cameras) => Task.CompletedTask;
  }
}
