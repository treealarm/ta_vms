namespace VmsSingleton.Link;

/// <summary>
/// Link transport settings for a manifest Site or Node instance. The link is enabled only when
/// all of its variables are present: an absent configuration keeps the legacy standalone/core
/// startup path untouched, while a partial configuration fails at startup and names what is
/// missing — there is no silent fallback to a default address or generated key.
/// </summary>
public sealed record LinkOptions
{
  public const string RoleSite = "site";
  public const string RoleNode = "node";

  public const string PortEnv = "VMS_LINK_PORT";
  public const string IdentityEnv = "VMS_LINK_IDENTITY";
  public const string CertEnv = "VMS_LINK_TLS_CERT";
  public const string KeyEnv = "VMS_LINK_TLS_KEY";
  public const string CaEnv = "VMS_LINK_TLS_CA";
  public const string MembershipEnv = "VMS_LINK_MEMBERSHIP_FILE";
  public const string HeartbeatEnv = "VMS_LINK_HEARTBEAT_MS";
  public const string ReconnectMinEnv = "VMS_LINK_RECONNECT_MIN_MS";
  public const string ReconnectMaxEnv = "VMS_LINK_RECONNECT_MAX_MS";
  public const string CallTimeoutEnv = "VMS_LINK_CALL_TIMEOUT_MS";
  public const string OutboundPollEnv = "VMS_LINK_OUTBOUND_POLL_MS";
  public const string OutboundMaxInFlightEnv = "VMS_LINK_OUTBOUND_MAX_IN_FLIGHT";
  public const string StateReconcileEnv = "VMS_LINK_STATE_RECONCILE_MS";

  private static readonly string[] Required =
  [
    PortEnv, IdentityEnv, CertEnv, KeyEnv, CaEnv, MembershipEnv,
  ];

  public const int DefaultHeartbeatMs = 15_000;
  public const int DefaultReconnectMinMs = 1_000;
  public const int DefaultReconnectMaxMs = 60_000;
  public const int DefaultCallTimeoutMs = 30_000;
  public const int DefaultOutboundMaxInFlight = 4;

  public required string Role { get; init; }
  public required int LocalPort { get; init; }
  public required int LinkPort { get; init; }
  public required string Identity { get; init; }
  public required string CertPath { get; init; }
  public required string KeyPath { get; init; }
  public required string CaPath { get; init; }
  public required string MembershipPath { get; init; }
  public TimeSpan HeartbeatInterval { get; init; }
  public TimeSpan ReconnectMin { get; init; }
  public TimeSpan ReconnectMax { get; init; }
  public TimeSpan CallTimeout { get; init; }
  /// <summary>
  /// How often the Site re-reads the node's current generation and compares it with the last
  /// applied generation the node reported, even when no configuration-change signal arrived.
  /// </summary>
  public TimeSpan GenerationCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

  /// <summary>Idle poll interval while the Node waits for new outbound journal rows or streams.</summary>
  public TimeSpan OutboundPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

  /// <summary>
  /// Maximum outbound journal batches in flight per Node session. Streams take turns through this
  /// shared budget so a slow or large stream does not occupy every data slot while control
  /// heartbeats stay on their separate stream.
  /// </summary>
  public int OutboundMaxInFlight { get; init; } = 4;

  /// <summary>
  /// How often the Node starts a paginated replaceable-state snapshot in addition to the one
  /// taken immediately after the handshake; contract 47 asks for a periodic full reconcile.
  /// </summary>
  public TimeSpan StateReconcileInterval { get; init; } = TimeSpan.FromMinutes(15);

  /// <summary>
  /// Null when none of the VMS_LINK_* variables is set (legacy/dev layout). Throws when the link
  /// is configured only partially, when the role does not allow it, or when a value is invalid.
  /// </summary>
  public static LinkOptions? TryFromEnvironment(string role, int localPort)
  {
    var normalizedRole = (role ?? string.Empty).Trim().ToLowerInvariant();
    var values = Required.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    string[] allVariables =
    [
      .. Required, HeartbeatEnv, ReconnectMinEnv, ReconnectMaxEnv, CallTimeoutEnv, OutboundPollEnv,
      OutboundMaxInFlightEnv, StateReconcileEnv,
    ];
    // Forwarding variables such as VMS_LINK_FORWARD_APP_ID belong to other services and must not
    // turn a link configuration on in VmsSingleton by themselves.
    var anyLinkVariable = allVariables.Any(name =>
      !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)));
    if (!anyLinkVariable)
      return null;

    if (normalizedRole is not (RoleSite or RoleNode))
      throw new InvalidOperationException(
        $"VMS_LINK_* is configured, but TAVMS_ROLE is '{normalizedRole}' (the link is only for manifest site/node contours)");

    var missing = Required.Where(name => string.IsNullOrWhiteSpace(values[name])).ToArray();
    if (missing.Length > 0)
      throw new InvalidOperationException(
        $"Link transport is partially configured; missing required environment variable(s): {string.Join(", ", missing)}");

    if (!int.TryParse(values[PortEnv], out var linkPort) || linkPort is <= 0 or > 65535)
      throw new InvalidOperationException($"Required environment variable '{PortEnv}' must be a valid TCP port");
    if (linkPort == localPort)
      throw new InvalidOperationException(
        $"'{PortEnv}' must differ from the local Dapr listener port {localPort}: the link entry is a separate listener");

    foreach (var (name, path) in new[]
             {
               (CertEnv, values[CertEnv]!), (KeyEnv, values[KeyEnv]!),
               (CaEnv, values[CaEnv]!), (MembershipEnv, values[MembershipEnv]!),
             })
    {
      if (!File.Exists(path))
        throw new InvalidOperationException(
          $"Environment variable '{name}' points at a missing file: '{path}'");
    }

    var heartbeat = ParseInterval(HeartbeatEnv, DefaultHeartbeatMs);
    var reconnectMin = ParseInterval(ReconnectMinEnv, DefaultReconnectMinMs);
    var reconnectMax = ParseInterval(ReconnectMaxEnv, DefaultReconnectMaxMs);
    if (reconnectMin > reconnectMax)
      throw new InvalidOperationException(
        $"'{ReconnectMinEnv}' must not exceed '{ReconnectMaxEnv}'");

    return new LinkOptions
    {
      Role = normalizedRole,
      LocalPort = localPort,
      LinkPort = linkPort,
      Identity = values[IdentityEnv]!.Trim(),
      CertPath = values[CertEnv]!,
      KeyPath = values[KeyEnv]!,
      CaPath = values[CaEnv]!,
      MembershipPath = values[MembershipEnv]!,
      HeartbeatInterval = heartbeat,
      ReconnectMin = reconnectMin,
      ReconnectMax = reconnectMax,
      CallTimeout = ParseInterval(CallTimeoutEnv, DefaultCallTimeoutMs),
      OutboundPollInterval = ParseInterval(OutboundPollEnv, 500),
      OutboundMaxInFlight = ParsePositiveInt(OutboundMaxInFlightEnv, DefaultOutboundMaxInFlight),
      StateReconcileInterval = ParseInterval(StateReconcileEnv, 15 * 60 * 1000),
    };
  }

  private static int ParsePositiveInt(string name, int defaultMilliseconds)
  {
    var raw = Environment.GetEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(raw))
      return defaultMilliseconds;
    if (!int.TryParse(raw, out var value) || value <= 0)
      throw new InvalidOperationException(
        $"Required environment variable '{name}' must be a positive integer");
    return value;
  }

  private static TimeSpan ParseInterval(string name, int defaultMs)
  {
    var raw = Environment.GetEnvironmentVariable(name);
    if (string.IsNullOrWhiteSpace(raw))
      return TimeSpan.FromMilliseconds(defaultMs);
    if (!int.TryParse(raw, out var ms) || ms <= 0)
      throw new InvalidOperationException(
        $"Required environment variable '{name}' must be a positive integer number of milliseconds");
    return TimeSpan.FromMilliseconds(ms);
  }
}
