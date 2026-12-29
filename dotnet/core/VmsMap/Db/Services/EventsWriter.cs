using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using VmsMap.Clients;
using VmsMap.Domain;
using VmsMap.Outbox;

namespace VmsMap.Db
{
  /// <summary>
  /// The one way an event enters the journal. It writes the event and, in the same transaction, the
  /// outbox row that announces it — so a crash between the commit and the publish cannot lose the
  /// reaction. The row is written only for an event that was actually inserted: re-publishing an
  /// old event would start a subscription created after it.
  /// </summary>
  public sealed class EventsWriter
  {
    private readonly VmsMapDbContext _db;
    private readonly IEventsService _events;
    private readonly DeviceHistoryGate _history;
    private readonly MapMaintenanceGate? _maintenanceGate;

    public EventsWriter(
      VmsMapDbContext db, IEventsService events, DeviceHistoryGate? history = null,
      MapMaintenanceGate? maintenanceGate = null)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _events = events ?? throw new ArgumentNullException(nameof(events));
      _history = history ?? new DeviceHistoryGate(db);
      _maintenanceGate = maintenanceGate;
    }

    public async Task<IReadOnlyList<string>> WriteAsync(
      List<EventDTO> events, CancellationToken ct = default)
    {
      if (events.Count == 0)
        return [];
      // The event and its outbox row are written with raw commands in one transaction; the whole
      // unit is gated against the backup barrier.
      using var hold = _maintenanceGate?.Enter();

      var ownsTransaction = _db.Database.IsRelational()
        && _db.Database.CurrentTransaction is null;
      await using var tx = ownsTransaction
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      // A device in the trash has no live node, and its history must not gain rows while it is
      // out or being purged. The gate takes the device lock in this same transaction, so the
      // check is serialised with the device's removal.
      var writable = await _history.FilterEventsAsync(events, ct);
      if (writable.Count == 0)
      {
        if (tx is not null)
          await tx.CommitAsync(ct);
        return [];
      }

      var inserted = await _events.InsertManyAsync(writable.ToList());

      if (_db.Database.IsRelational() && inserted.Count > 0)
      {
        var connection = (NpgsqlConnection)_db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)_db.Database.CurrentTransaction!.GetDbTransaction();

        foreach (var id in inserted)
        {
          await using var command = new NpgsqlCommand("""
            INSERT INTO map_outbox (topic, payload)
            VALUES ($1, jsonb_build_object('event_id', $2::uuid));
            """, connection, transaction);
          command.Parameters.AddWithValue(MapTopics.EventCreated);
          command.Parameters.AddWithValue(Guid.Parse(id));
          await command.ExecuteNonQueryAsync(ct);
        }
      }

      if (tx is not null)
        await tx.CommitAsync(ct);

      return inserted;
    }
  }
}
