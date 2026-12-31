using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsFs.Tests;

public sealed class NodeWriteAdmissionTests
{
  private const string ReadOnlyState = "read_only";
  private const string AdmittedState = "admitted";
  private const string AppliedStatus = "applied";
  private const string UnprovisionedStatus = "unprovisioned";
  private const string CorruptStatus = "corrupt";
  private const string UnavailableMessage = "sidecar down";
  private const string CorruptDetail = "active configuration copy generation 1 is corrupt: hash mismatch";
  private const string ConfirmationDetail = "operator confirmation required";
  private const string UnavailableFragment = "unavailable";

  [Fact]
  public async Task Local_gate_allows_only_explicit_admitted_and_valid_applied_state()
  {
    var cfg = new SwitchableCfg();
    var siteGate = new LocalNodeWriteGate(cfg, NullLogger.Instance, enabled: false);
    Assert.Null(await siteGate.CheckAsync(CancellationToken.None));
    Assert.Equal(0, cfg.AdmissionCalls);

    var gate = new LocalNodeWriteGate(cfg, NullLogger.Instance, enabled: true);

    cfg.AdmissionState = ReadOnlyState;
    cfg.AdmissionDetail = ConfirmationDetail;
    var refused = await gate.CheckAsync(CancellationToken.None);
    Assert.NotNull(refused);
    Assert.Contains(ReadOnlyState, refused, StringComparison.Ordinal);
    Assert.Contains(ConfirmationDetail, refused, StringComparison.Ordinal);
    Assert.Equal(0, cfg.ApplyCalls);

    // Any non-admitted value, including an empty state, is not a permission to write.
    cfg.AdmissionState = string.Empty;
    cfg.AdmissionDetail = string.Empty;
    Assert.NotNull(await gate.CheckAsync(CancellationToken.None));

    cfg.AdmissionState = AdmittedState;
    cfg.ApplyStatus = UnprovisionedStatus;
    cfg.ApplyDetail = "no configuration copy has been applied";
    var unprovisioned = await gate.CheckAsync(CancellationToken.None);
    Assert.NotNull(unprovisioned);
    Assert.Contains(UnprovisionedStatus, unprovisioned, StringComparison.Ordinal);

    cfg.ApplyStatus = CorruptStatus;
    cfg.ApplyDetail = CorruptDetail;
    var corrupt = await gate.CheckAsync(CancellationToken.None);
    Assert.NotNull(corrupt);
    Assert.Contains(CorruptStatus, corrupt, StringComparison.Ordinal);
    Assert.Contains(CorruptDetail, corrupt, StringComparison.Ordinal);

    cfg.ApplyStatus = AppliedStatus;
    cfg.ApplyDetail = string.Empty;
    Assert.Null(await gate.CheckAsync(CancellationToken.None));

    // An unavailable local RPC is never treated as approval.
    cfg.FailAdmission = true;
    var admissionDown = await gate.CheckAsync(CancellationToken.None);
    Assert.NotNull(admissionDown);
    Assert.Contains(UnavailableFragment, admissionDown, StringComparison.OrdinalIgnoreCase);

    cfg.FailAdmission = false;
    cfg.FailApplyState = true;
    var applyDown = await gate.CheckAsync(CancellationToken.None);
    Assert.NotNull(applyDown);
    Assert.Contains(UnavailableFragment, applyDown, StringComparison.OrdinalIgnoreCase);

    cfg.FailApplyState = false;
    Assert.Null(await gate.CheckAsync(CancellationToken.None));
  }

  internal sealed class SwitchableCfg() : CfgService.CfgServiceClient(
    DaprClient.CreateInvocationInvoker("no-such-cfg"))
  {
    public string AdmissionState { get; set; } = AdmittedState;
    public string AdmissionDetail { get; set; } = string.Empty;
    public string ApplyStatus { get; set; } = AppliedStatus;
    public string ApplyDetail { get; set; } = string.Empty;
    public bool FailAdmission { get; set; }
    public bool FailApplyState { get; set; }
    public int AdmissionCalls { get; private set; }
    public int ApplyCalls { get; private set; }

    public override AsyncUnaryCall<NodeWriteAdmissionState> GetNodeWriteAdmissionAsync(
      Empty request, CallOptions options)
    {
      AdmissionCalls++;
      if (FailAdmission)
        throw new RpcException(new Status(StatusCode.Unavailable, UnavailableMessage));
      return Unary(new NodeWriteAdmissionState
      {
        State = AdmissionState,
        Detail = AdmissionDetail,
      });
    }

    public override AsyncUnaryCall<NodeConfigApplyState> GetNodeConfigApplyStateAsync(
      Empty request, CallOptions options)
    {
      ApplyCalls++;
      if (FailApplyState)
        throw new RpcException(new Status(StatusCode.Unavailable, UnavailableMessage));
      return Unary(new NodeConfigApplyState
      {
        Status = ApplyStatus,
        Detail = ApplyDetail,
      });
    }

    private static AsyncUnaryCall<T> Unary<T>(T value) => new(
      Task.FromResult(value), Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess, () => [], () => { });
  }
}
