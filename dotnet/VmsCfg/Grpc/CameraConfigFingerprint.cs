using System.Text.Json.Nodes;
using Vms.Cfg;
using VmsIntegration.Manifest;

namespace VmsCfg;

// The declarative part of a camera's configuration, as one comparable string. Runtime facts — the
// active schedule, the resolved STUN URL, stream statistics, alarm/manual overrides — are not part
// of it: they change on their own and must not move config_revision.
//
// "Absent means no opinion" survives the comparison: a missing store_tracks keeps the stored
// choice, and a zero declared size keeps the size a discovery or an encoder told us.
public static class CameraConfigFingerprint
{
  public static CameraSetup Normalize(CameraSetup request, CameraSetup? stored)
  {
    if (stored is null)
      return request;

    var normalized = request.Clone();
    if (!normalized.HasStoreTracks)
    {
      normalized.StoreTracks = stored.StoreTracks;
    }

    var byName = stored.Streams.ToDictionary(s => s.StreamName, StringComparer.Ordinal);
    foreach (var stream in normalized.Streams)
    {
      if (byName.TryGetValue(stream.StreamName, out var previous))
      {
        if (stream.DeclaredWidth == 0)
          stream.DeclaredWidth = previous.DeclaredWidth;
        if (stream.DeclaredHeight == 0)
          stream.DeclaredHeight = previous.DeclaredHeight;
      }
    }

    return normalized;
  }

  public static string Of(CameraSetup camera)
  {
    var streams = new JsonArray();
    foreach (var stream in camera.Streams.OrderBy(s => s.StreamName, StringComparer.Ordinal))
    {
      streams.Add(new JsonObject
      {
        ["stream_name"] = stream.StreamName,
        ["profile_token"] = stream.ProfileToken ?? string.Empty,
        ["path"] = stream.Path ?? string.Empty,
        ["web_rtc"] = stream.WebRtc,
        ["recording_profile_id"] = stream.RecordingProfile?.Id ?? string.Empty,
        ["disabled"] = stream.HasDisabled && stream.Disabled,
        ["recordable"] = !stream.HasRecordable || stream.Recordable,
        ["declared_width"] = stream.DeclaredWidth,
        ["declared_height"] = stream.DeclaredHeight,
      });
    }

    var value = new JsonObject
    {
      ["server_id"] = camera.ServerId ?? string.Empty,
      ["name"] = camera.Name ?? string.Empty,
      ["cred_user"] = camera.Cred?.User ?? string.Empty,
      ["cred_pass"] = camera.Cred?.Pass ?? string.Empty,
      ["onvif_ip"] = camera.OnvifConn?.Ip ?? string.Empty,
      ["onvif_port"] = camera.OnvifConn?.Port ?? 0,
      ["onvif_xaddr"] = camera.OnvifConn?.Xaddr ?? string.Empty,
      ["media_mtx_server_id"] = camera.MediaMtxServerId ?? string.Empty,
      ["edge_backfill_stream"] = camera.EdgeBackfillStream ?? string.Empty,
      ["roi_transcode"] = camera.RoiTranscode,
      ["roi_delay_hours"] = camera.RoiDelayHours,
      ["roi_min_coverage"] = camera.RoiMinCoverage,
      ["roi_max_coverage"] = camera.RoiMaxCoverage,
      ["onvif_metadata_disabled"] = camera.OnvifMetadataDisabled,
      ["has_telemetry"] = camera.HasTelemetry,
      ["geo_from_device"] = camera.GeoFromDevice,
      ["store_tracks"] = camera.StoreTracks,
      ["streams"] = streams,
    };

    return JsonCanonicalizer.Canonicalize(value);
  }
}
