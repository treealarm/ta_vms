using Npgsql;
using Vms.Cfg;

namespace VmsCfg;

public readonly record struct LinkSessionReservationResult(bool Success, ulong SessionNumber, string Message);

public sealed record LinkMembershipListRecord(
  string AuthorityId,
  string MemberId,
  string MembershipId,
  string LinkId,
  bool Active,
  ulong LastReservedSessionNumber);

public sealed record LinkMembershipRecord(
  string AuthorityId,
  string MemberId,
  string MembershipId,
  string LinkId,
  bool Active,
  ulong AcceptedSessionNumber,
  ulong LiveSessionNumber);

/// <summary>
/// Durable link membership records and session high-water marks for the 47c transport. The Site
/// reserves a strictly higher session number for an active membership before publishing a
/// session; the Node records the highest welcome number it accepted before installing the
/// session. Rows are provisioned by tests until plan 47h adds the product join protocol.
/// </summary>
public class LinkMembershipStorage(NpgsqlDataSource dataSource)
{
  private readonly NpgsqlDataSource _dataSource = dataSource;

  /// <summary>
  /// Reserves the next session number for an active membership. The increment commits before
  /// the caller sends a welcome, so a crash after reservation skips a number instead of reusing
  /// it. A missing, inactive or mismatched membership record reserves nothing.
  /// </summary>
  public async Task<LinkSessionReservationResult> ReserveSessionNumberAsync(
    string authorityId,
    string memberId,
    string membershipId,
    string linkId,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(authorityId) || string.IsNullOrWhiteSpace(memberId) ||
        string.IsNullOrWhiteSpace(membershipId) || string.IsNullOrWhiteSpace(linkId))
      return new LinkSessionReservationResult(false, 0, "link membership identifiers are incomplete");

    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);
    await using var command = new NpgsqlCommand("""
      UPDATE link_membership
      SET next_session_number = next_session_number + 1
      WHERE authority_id = $1
        AND member_id = $2
        AND membership_id = $3
        AND link_id = $4
        AND active
      RETURNING next_session_number - 1;
      """, connection, tx);
    command.Parameters.AddWithValue(authorityId);
    command.Parameters.AddWithValue(memberId);
    command.Parameters.AddWithValue(membershipId);
    command.Parameters.AddWithValue(linkId);
    var reserved = await command.ExecuteScalarAsync(ct);
    if (reserved is null)
    {
      await tx.RollbackAsync(ct);
      return new LinkSessionReservationResult(false, 0, "link membership is not current and active");
    }

    await tx.CommitAsync(ct);
    return new LinkSessionReservationResult(true, (ulong)(long)reserved, string.Empty);
  }

  /// <summary>
  /// Records a welcome session number on the Node. It must exceed the persisted maximum for an
  /// active membership: a stale number is refused without changing the record. Skipping numbers
  /// is allowed. The update commits before the caller installs the session locally.
  /// </summary>
  public async Task<OperationStatus> RecordSessionNumberAsync(
    string authorityId,
    string memberId,
    string membershipId,
    string linkId,
    ulong sessionNumber,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(authorityId) || string.IsNullOrWhiteSpace(memberId) ||
        string.IsNullOrWhiteSpace(membershipId) || string.IsNullOrWhiteSpace(linkId))
      return new OperationStatus { Success = false, Message = "link membership identifiers are incomplete" };
    if (sessionNumber == 0 || sessionNumber > long.MaxValue)
      return new OperationStatus { Success = false, Message = "session number is out of range" };

    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);
    await using var command = new NpgsqlCommand("""
      UPDATE link_membership
      SET accepted_session_number = $5
      WHERE authority_id = $1
        AND member_id = $2
        AND membership_id = $3
        AND link_id = $4
        AND active
        AND accepted_session_number < $5
      RETURNING accepted_session_number;
      """, connection, tx);
    command.Parameters.AddWithValue(authorityId);
    command.Parameters.AddWithValue(memberId);
    command.Parameters.AddWithValue(membershipId);
    command.Parameters.AddWithValue(linkId);
    command.Parameters.AddWithValue((long)sessionNumber);
    var recorded = await command.ExecuteScalarAsync(ct);
    if (recorded is null)
    {
      await tx.RollbackAsync(ct);
      return new OperationStatus
      {
        Success = false,
        Message = "link membership is not current and active, or the session number is not newer than the accepted maximum",
      };
    }

    await tx.CommitAsync(ct);
    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// The active membership record of this VmsCfg (or any record when none is active yet): a
  /// producer stamps its facts with the membership epoch and the live session number. Null when
  /// no record was provisioned.
  /// </summary>
  public async Task<LinkMembershipRecord?> GetAsync(string? memberId, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      SELECT authority_id, member_id, membership_id, link_id, active,
             accepted_session_number, live_session_number
      FROM link_membership
      WHERE ($1 = '' OR member_id = $1)
      ORDER BY active DESC, membership_id
      LIMIT 1;
      """);
    command.Parameters.AddWithValue((memberId ?? string.Empty).Trim());
    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;
    return new LinkMembershipRecord(
      reader.GetString(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.GetString(3),
      reader.GetBoolean(4),
      (ulong)reader.GetInt64(5),
      (ulong)reader.GetInt64(6));
  }

  /// <summary>Records the session currently admitted on this Node; only an active membership whose
  /// accepted maximum covers the number can become live.</summary>
  public async Task<OperationStatus> MarkLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(memberId) || string.IsNullOrWhiteSpace(membershipId) ||
        sessionNumber == 0 || sessionNumber > long.MaxValue)
      return new OperationStatus { Success = false, Message = "link membership or session number is invalid" };
    await using var command = _dataSource.CreateCommand("""
      UPDATE link_membership
      SET live_session_number = $3
      WHERE member_id = $1
        AND membership_id = $2
        AND active
        AND accepted_session_number >= $3
      RETURNING live_session_number;
      """);
    command.Parameters.AddWithValue(memberId.Trim());
    command.Parameters.AddWithValue(membershipId.Trim());
    command.Parameters.AddWithValue((long)sessionNumber);
    var updated = await command.ExecuteScalarAsync(ct);
    return updated is null
      ? new OperationStatus { Success = false, Message = "link membership is not active or the session was not accepted" }
      : new OperationStatus { Success = true };
  }

  /// <summary>Clears the live marker at session close, or forces it clear at startup.</summary>
  public async Task<OperationStatus> ClearLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(memberId) || string.IsNullOrWhiteSpace(membershipId))
      return new OperationStatus { Success = false, Message = "link membership identifiers are incomplete" };
    if (sessionNumber > long.MaxValue)
      return new OperationStatus { Success = false, Message = "session number is out of range" };
    await using var command = _dataSource.CreateCommand("""
      UPDATE link_membership
      SET live_session_number = 0
      WHERE member_id = $1
        AND membership_id = $2
        AND ($3::bigint = 0 OR live_session_number = $3);
      """);
    command.Parameters.AddWithValue(memberId.Trim());
    command.Parameters.AddWithValue(membershipId.Trim());
    command.Parameters.AddWithValue((long)sessionNumber);
    await command.ExecuteNonQueryAsync(ct);
    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// The Site durable link journal: active memberships that reserved at least one session, with
  /// the last reserved number. Used after a Site restart to retry closing every receiver barrier
  /// for the sessions that are no longer live.
  /// </summary>
  public async Task<List<LinkMembershipListRecord>> ListReservedAsync(CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      SELECT authority_id, member_id, membership_id, link_id, active,
             next_session_number - 1
      FROM link_membership
      WHERE active AND next_session_number > 1
      ORDER BY member_id, membership_id;
      """);
    var rows = new List<LinkMembershipListRecord>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      rows.Add(new LinkMembershipListRecord(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetBoolean(4),
        (ulong)reader.GetInt64(5)));
    }
    return rows;
  }
}
