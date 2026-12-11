using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;
using VmsMap.Db;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Turns a manifest's state descriptors into rows of <c>object_state_descriptions</c>, and answers
  /// what a state code means. The dictionary is shared by every device kind: a code is globally
  /// unique, and the registration of a manifest already refuses a code whose class disagrees.
  /// </summary>
  /// <remarks>
  /// The class decides the colour and whether the state aggregates into ALARM. Only the alarm class
  /// does; warning and info colour the node without raising anything, exactly as the camera's
  /// NO_VIDEO does. The rows are inserted once — the descriptor is read from a cache, not from the
  /// database — and an existing row is never rewritten, because an administrator may have edited
  /// its text.
  /// </remarks>
  internal sealed class DeviceStateDictionary(VmsMapDbContext db)
  {
    public const string Connected = "CONNECTED";
    public const string Unknown = "UNKNOWN";
    public const string Offline = "OFFLINE";
    public const string Disabled = "DISABLED";

    /// <summary>The state a device shows while the catalog says it is disabled.</summary>
    public const string DisabledState = Disabled;

    public async Task MaterializeAsync(DeviceKindDescriptor descriptor, CancellationToken ct)
    {
      var wanted = descriptor.States
        .Where(state => !string.IsNullOrWhiteSpace(state.Code))
        .Select(state => (Code: state.Code, Class: state.Class))
        .ToList();

      if (db.Database.IsRelational())
      {
        foreach (var (code, stateClass) in wanted)
        {
          var (color, alarm) = Describe(stateClass);
          await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO object_state_descriptions (state, state_descr, state_color, alarm)
            VALUES ({code}, {code}, {color}, {alarm})
            ON CONFLICT (state) DO NOTHING;
            """, ct);
        }

        return;
      }

      var existing = await db.ObjectStateDescriptions.AsNoTracking()
        .Where(d => wanted.Select(w => w.Code).Contains(d.state))
        .Select(d => d.state)
        .ToListAsync(ct);
      var known = existing.ToHashSet(StringComparer.Ordinal);

      foreach (var (code, stateClass) in wanted.Where(w => !known.Contains(w.Code)))
      {
        var (color, alarm) = Describe(stateClass);
        db.ObjectStateDescriptions.Add(new DBObjectStateDescription
        {
          state = code,
          state_descr = code,
          state_color = color,
          alarm = alarm,
        });
      }

      await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The code itself when the kind declares it, <c>UNKNOWN</c> otherwise. A device may report a
    /// code its manifest lost between two registrations; that is a warning for the operator, not a
    /// state the map invents.
    /// </summary>
    public static string Resolve(DeviceKindDescriptor descriptor, string? code)
    {
      if (string.IsNullOrWhiteSpace(code))
        return Unknown;

      return descriptor.States.Any(state =>
        string.Equals(state.Code, code, StringComparison.Ordinal))
        ? code
        : Unknown;
    }

    /// <summary>The state the kind declares for losing its connection, <c>OFFLINE</c> by default.</summary>
    public static string ConnectionLoss(DeviceKindDescriptor descriptor) =>
      string.IsNullOrWhiteSpace(descriptor.ConnectionLossState)
        ? Offline
        : descriptor.ConnectionLossState;

    /// <summary>Colour and alarm flag of a state class.</summary>
    public static (string Color, bool Alarm) Describe(string? stateClass) =>
      stateClass?.Trim().ToLowerInvariant() switch
      {
        "alarm" => ("#FF0000", true),
        "warning" => ("#FFC107", false),
        "info" => ("#3399FF", false),
        "normal" => ("#00AA00", false),
        _ => ("#808080", false),
      };

    public static IReadOnlyList<(string Code, string Class)> Declared(
      DeviceKindDescriptor descriptor) =>
      descriptor.States
        .Where(state => !string.IsNullOrWhiteSpace(state.Code))
        .Select(state => (state.Code, state.Class))
        .ToList();
  }
}
