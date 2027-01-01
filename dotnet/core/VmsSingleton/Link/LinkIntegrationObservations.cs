using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;
using Vms.Link;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>Node side: reads the adapter registrations, manifests and heartbeats observed by this
/// Node's local VmsCfg. The Site receives them as facts, never as declarative writes.</summary>
public interface ILinkIntegrationObservationSource
{
  Task<IReadOnlyList<IntegrationObservation>> ListAsync(string serverId, CancellationToken ct);
}

public sealed class CfgLinkIntegrationObservationSource(CfgService.CfgServiceClient cfgClient)
  : ILinkIntegrationObservationSource
{
  public async Task<IReadOnlyList<IntegrationObservation>> ListAsync(
    string serverId, CancellationToken ct)
  {
    var response = await cfgClient.ListIntegrationObservationsAsync(
      new ListIntegrationObservationsRequest { ServerId = serverId }, cancellationToken: ct);
    return response.Observations.ToList();
  }
}

/// <summary>Site side: forwards authenticated Node observations to the Site's VmsCfg ingress,
/// which validates assignment and manifest but never creates declarations.</summary>
public interface ILinkIntegrationObservationSink
{
  Task ReportAsync(
    string serverId, IReadOnlyList<LinkIntegrationObservation> observations, CancellationToken ct);
}

public sealed class CfgLinkIntegrationObservationSink(CfgService.CfgServiceClient cfgClient)
  : ILinkIntegrationObservationSink
{
  public async Task ReportAsync(
    string serverId, IReadOnlyList<LinkIntegrationObservation> observations, CancellationToken ct)
  {
    var request = new ReportIntegrationObservationRequest { ServerId = serverId };
    foreach (var observation in observations)
    {
      var item = new IntegrationObservation
      {
        IntegrationId = observation.IntegrationId,
        AppId = observation.AppId,
        ApiVersion = observation.ApiVersion,
        Version = observation.Version,
        ManifestJson = observation.ManifestJson,
      };
      if (observation.RegisteredAt is not null)
        item.RegisteredAt = observation.RegisteredAt;
      if (observation.LastSeenAt is not null)
        item.LastSeenAt = observation.LastSeenAt;
      request.Observations.Add(item);
    }
    var response = await cfgClient.ReportIntegrationObservationAsync(request, cancellationToken: ct);
    if (!response.Success)
      throw new InvalidOperationException(
        $"Site VmsCfg refused integration observations for '{serverId}': {response.Message}");
  }
}

/// <summary>Node side link task: sends the local observation snapshot over the authenticated
/// session periodically. A Site outage or a rejected snapshot is logged and retried on the next
/// interval; control traffic is never blocked.</summary>
public sealed class NodeIntegrationObservationLink(
  ILinkIntegrationObservationSource source,
  TimeProvider time,
  ILogger<NodeIntegrationObservationLink> logger)
{
  internal TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

  public async Task RunAsync(
    LinkControl.LinkControlClient client, LinkMember self, LinkSession session, CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      try
      {
        var observed = await source.ListAsync(self.ServerId, ct);
        if (observed.Count > 0)
        {
          var batch = new LinkIntegrationObservationBatch();
          foreach (var item in observed)
          {
            var outgoing = new LinkIntegrationObservation
            {
              IntegrationId = item.IntegrationId,
              AppId = item.AppId,
              ApiVersion = item.ApiVersion,
              Version = item.Version,
              ManifestJson = item.ManifestJson,
            };
            if (item.RegisteredAt is not null)
              outgoing.RegisteredAt = item.RegisteredAt;
            if (item.LastSeenAt is not null)
              outgoing.LastSeenAt = item.LastSeenAt;
            batch.Observations.Add(outgoing);
          }
          using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
          callBudget.CancelAfter(TimeSpan.FromSeconds(5));
          var response = await client.ReportIntegrationObservationsAsync(
            batch,
            new CallOptions(
              headers: LinkInvocation.BuildCrossContourMetadata(
                null, self.ServerId, session.SessionId),
              deadline: time.GetUtcNow().UtcDateTime.AddSeconds(5),
              cancellationToken: callBudget.Token));
          if (!response.Success)
            logger.LogWarning(
              "Site VmsCfg refused integration observations from '{ServerId}': {Message}",
              self.ServerId, response.Message);
        }
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Reporting integration observations from '{ServerId}' failed; retrying",
          self.ServerId);
      }

      try
      {
        await Task.Delay(Interval, time, ct);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }
}
