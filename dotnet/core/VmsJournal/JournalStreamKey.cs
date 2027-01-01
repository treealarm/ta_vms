namespace VmsJournal;

/// <summary>
/// Identity of one dense journal stream: (membership_id, producer, receiver, partition). A new
/// membership epoch starts its own stream; an object's partition is fixed for the epoch.
/// </summary>
public sealed record JournalStreamKey(
  string MembershipId,
  string Producer,
  string Receiver,
  string Partition,
  string TargetParent = "")
{
  public const string DefaultPartition = "default";

  public override string ToString() =>
    $"{MembershipId}/{Producer}/{Receiver}/{Partition}";

  public static JournalStreamKey Create(
    string membershipId, string producer, string receiver, string targetParent = "",
    string partition = DefaultPartition)
  {
    if (string.IsNullOrWhiteSpace(membershipId))
      throw new ArgumentException("membership_id is required", nameof(membershipId));
    if (string.IsNullOrWhiteSpace(producer))
      throw new ArgumentException("producer is required", nameof(producer));
    if (string.IsNullOrWhiteSpace(receiver))
      throw new ArgumentException("receiver is required", nameof(receiver));
    return new JournalStreamKey(
      membershipId.Trim(), producer.Trim(), receiver.Trim(),
      string.IsNullOrWhiteSpace(partition) ? DefaultPartition : partition.Trim(),
      targetParent?.Trim() ?? string.Empty);
  }

  public JournalStreamKey WithoutParent() => this with { TargetParent = string.Empty };
}
