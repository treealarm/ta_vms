namespace VmsAnalytics;

/// <summary>
/// The deployment node this VmsAnalytics instance belongs to. Its media server id (OWN_SERVER_ID):
/// cameras of the node, its workers, crops on its disk and rows it wrote carry this id.
/// </summary>
public sealed record AnalyticsNode(string OwnServerId);
