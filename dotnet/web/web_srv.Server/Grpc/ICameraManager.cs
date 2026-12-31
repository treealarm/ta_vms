using web_srv.Types.Dto;

namespace web_srv
{
  public interface ICameraManager
  {
    Task<bool> Add(CameraSetupDto dto, CancellationToken ct = default);
    Task<bool> Remove(string id, CancellationToken ct = default);
    Task<List<CameraSetupDto>> List(CancellationToken ct = default);
    /// <summary>
    /// Camera ids currently assigned to one deployment node, read from the indexed
    /// camera_setup(server_id, camera_id) route — not the full camera listing. Used to decide
    /// whether a failing archive source may hold cameras the caller is allowed to see.
    /// </summary>
    Task<IReadOnlyList<string>> CameraIdsOnServer(string serverId, CancellationToken ct = default);
    /// <summary>Camera ids that have an enabled analytics watch (used to gate the live bbox overlay).</summary>
    Task<HashSet<string>> AnalyticsEnabledCameraIds(CancellationToken ct = default);
    /// <summary>Whether one camera has an enabled analytics watch (per-camera variant for the state poll).</summary>
    Task<bool> HasEnabledAnalyticsWatch(string cameraId, CancellationToken ct = default);
    Task<List<MediaServerNodeDto>> ListServers(CancellationToken ct = default);
    Task<bool> SetSetup(CameraSetupDto dto, CancellationToken ct = default);
    Task<CameraSetupDto?> Get(string id, CancellationToken ct = default);
    /// <summary>Starts a Site-owned move operation; returns its id and phase.</summary>
    Task<CameraMoveDto> BeginCameraMove(string cameraId, string toServerId, CancellationToken ct = default);
    Task<CameraMoveDto?> GetCameraMove(string cameraId, CancellationToken ct = default);
    Task<CameraMoveDto> CancelCameraMove(string moveId, CancellationToken ct = default);

    /// <summary>Armed flag, or null when VmsCfg could not answer — the caller leaves it unknown.</summary>
    Task<bool?> GetArmed(string cameraId, CancellationToken ct = default);

    Task<List<MediaMtxServerDto>> ListMediaMtxServers(CancellationToken ct = default);
    Task<(bool Success, string Message)> UpsertMediaMtxServer(MediaMtxServerDto dto, CancellationToken ct = default);
    Task<(bool Success, string Message)> RemoveMediaMtxServer(string id, CancellationToken ct = default);
    /// <summary>Read-only effective MediaMTX destination: explicit override -> node default -> null.</summary>
    Task<MediaMtxServerDto?> GetCameraMediaMtxServer(string cameraId, CancellationToken ct = default);
    /// <summary>
    /// Declarative configuration generation a command for this node depends on. On the Site this is
    /// the desired generation; on a Node its applied generation. Forwarded in control commands so
    /// the Node can gate them on its local media-server consumer.
    /// </summary>
    Task<ulong> GetNodeConfigGeneration(string serverId, CancellationToken ct = default);
  }
}
