using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VmsMap.Tests;

// The lock order is a correctness rule, not a convention: one handler that takes the alarm lock
// before the camera-state lock deadlocks against every other writer. It is enforced by reading the
// source, because a test that merely ran two writers would pass until the unlucky interleaving.
// Which operation takes which key, and what each key protects, is docs/maps/locks.md.
public class MapLockTests
{
  // The fixtures these tests share.
  private const string DotnetDirectory = "dotnet";
  private const string CoreDirectory = "core";
  private const string VmsMapDirectory = "VmsMap";
  private const string MapLocksFile = "MapLocks.cs";

  private static IEnumerable<string> Sources()
  {
    var root = AppContext.BaseDirectory;
    while (root is not null
           && !Directory.Exists(Path.Combine(root, DotnetDirectory, CoreDirectory, VmsMapDirectory)))
      root = Path.GetDirectoryName(root);

    if (root is null)
      throw new InvalidOperationException("Could not find the repository root from " + AppContext.BaseDirectory);

    return Directory
      .EnumerateFiles(Path.Combine(root, DotnetDirectory, CoreDirectory, VmsMapDirectory), "*.cs",
        SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
  }

  [Fact]
  public void AdvisoryLocksAreOnlyTakenThroughMapLocks()
  {
    var offenders = Sources()
      .Where(f => File.ReadAllText(f).Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
      .Select(Path.GetFileName)
      .Where(name => name != MapLocksFile)
      .ToList();

    Assert.Empty(offenders);
  }

  // The total order is device-node → camera-state → camera-placement → alarm → device-diagram →
  // hierarchy. A file's first occurrence of each name says nothing about the next method: a
  // correct sequence near the top and a reversed one further down would pass. So each method body
  // is checked on its own — the acquisitions in it must read in the one order. `AcquireAllAsync`
  // is the camera-state and alarm pair, in that order.
  private static readonly (string Name, int[] Ranks)[] Acquisitions =
  [
    ("AcquireDeviceNodeAsync", [0]),
    ("AcquireCameraStateAsync", [1]),
    ("AcquireDevicePlacementAsync", [2]),
    ("AcquireAlarmAsync", [3]),
    ("AcquireDeviceDiagramAsync", [4]),
    ("AcquireHierarchyAsync", [5]),
    ("AcquireAllAsync", [1, 3]),
  ];

  [Fact]
  public void TheMapLocksAreTakenInTheOneOrderInsideEveryMethod()
  {
    var offenders = new List<string>();

    foreach (var file in Sources())
    {
      var masked = Mask(File.ReadAllText(file));
      var bodies = MethodBodies(masked);
      var groups = new Dictionary<int, List<(int Position, int Rank)>>();

      foreach (var (position, rank) in Tokens(masked))
      {
        // The innermost method body that holds the token: a local function or a lambda's own
        // block is left to the method around it, since its braces do not follow a parameter list.
        var body = bodies
          .Where(b => b.Start < position && position < b.End)
          .OrderBy(b => b.End - b.Start)
          .Select(b => (int?)b.Start)
          .FirstOrDefault();
        if (body is null)
          continue; // a declaration, not an acquisition inside a body

        if (!groups.TryGetValue(body.Value, out var list))
          groups[body.Value] = list = [];
        list.Add((position, rank));
      }

      foreach (var tokens in groups.Values)
      {
        var ordered = tokens.OrderBy(t => t.Position).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
          if (ordered[i].Rank >= ordered[i - 1].Rank)
            continue;
          var line = masked[..ordered[i].Position].Count(c => c == '\n') + 1;
          offenders.Add(
            $"{Path.GetFileName(file)}:{line}: " +
            $"{NameOf(ordered[i].Rank)} after {NameOf(ordered[i - 1].Rank)}");
          break;
        }
      }
    }

    Assert.Empty(offenders);
  }

  private static string NameOf(int rank) => rank switch
  {
    0 => "device-node",
    1 => "camera-state",
    2 => "camera-placement",
    3 => "alarm",
    4 => "device-diagram",
    _ => "hierarchy",
  };

  private static List<(int Position, int Rank)> Tokens(string masked)
  {
    var tokens = new List<(int, int)>();
    foreach (var (name, ranks) in Acquisitions)
    {
      var at = masked.IndexOf(name, StringComparison.Ordinal);
      while (at >= 0)
      {
        foreach (var rank in ranks)
          tokens.Add((at, rank));
        at = masked.IndexOf(name, at + name.Length, StringComparison.Ordinal);
      }
    }

    return tokens;
  }

  // A block whose opening brace follows a parameter list, minus the control-flow statements that
  // have one too. A class body follows an identifier and a lambda's block follows `=>`, so neither
  // is mistaken for a method. An object initializer after a constructor call is taken for a body,
  // which changes nothing: it cannot take a lock. A method this misses — one with a `where` clause
  // after its parameter list — is one the check does not see, not one it passes wrongly.
  private static List<(int Start, int End)> MethodBodies(string masked)
  {
    var open = new Stack<int>();
    var bodies = new List<(int, int)>();
    for (var i = 0; i < masked.Length; i++)
    {
      if (masked[i] == '{')
      {
        open.Push(i);
      }
      else if (masked[i] == '}' && open.Count > 0)
      {
        var start = open.Pop();
        var before = start - 1;
        while (before >= 0 && char.IsWhiteSpace(masked[before]))
          before--;
        if (before >= 0 && masked[before] == ')' && !IsControlFlow(masked, before))
          bodies.Add((start, i));
      }
    }

    return bodies;
  }

  private static readonly string[] ControlFlowKeywords =
  [
    "if", "for", "foreach", "while", "switch", "using", "lock", "catch", "when", "fixed",
  ];

  private static bool IsControlFlow(string masked, int closeParen)
  {
    var depth = 0;
    var i = closeParen;
    for (; i >= 0; i--)
    {
      if (masked[i] == ')')
        depth++;
      else if (masked[i] == '(' && --depth == 0)
        break;
    }

    if (i <= 0)
      return false;

    var end = i - 1;
    while (end >= 0 && char.IsWhiteSpace(masked[end]))
      end--;
    var start = end;
    while (start >= 0 && (char.IsLetterOrDigit(masked[start]) || masked[start] == '_'))
      start--;
    var keyword = masked[(start + 1)..(end + 1)];
    return ControlFlowKeywords.Contains(keyword, StringComparer.Ordinal);
  }

  // The text with comments, strings and character literals blanked out, so a brace inside a SQL
  // string or a name in a comment cannot move a block boundary. Newlines are kept, so a position
  // still names its line.
  private static string Mask(string text)
  {
    var chars = text.ToCharArray();
    var i = 0;
    while (i < chars.Length)
    {
      if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '/')
      {
        while (i < chars.Length && chars[i] != '\n')
          chars[i++] = ' ';
      }
      else if (chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
      {
        chars[i++] = ' ';
        chars[i++] = ' ';
        while (i < chars.Length && !(chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/'))
        {
          if (chars[i] != '\n')
            chars[i] = ' ';
          i++;
        }

        if (i < chars.Length)
        {
          chars[i++] = ' ';
          if (i < chars.Length)
            chars[i++] = ' ';
        }
      }
      else if (chars[i] == '"')
      {
        var verbatim = i > 0 && chars[i - 1] == '@';
        chars[i++] = ' ';
        while (i < chars.Length)
        {
          if (!verbatim && chars[i] == '\\' && i + 1 < chars.Length)
          {
            chars[i++] = ' ';
            chars[i++] = ' ';
            continue;
          }

          if (chars[i] == '"')
          {
            if (verbatim && i + 1 < chars.Length && chars[i + 1] == '"')
            {
              chars[i++] = ' ';
              chars[i++] = ' ';
              continue;
            }

            chars[i++] = ' ';
            break;
          }

          if (chars[i] != '\n')
            chars[i] = ' ';
          i++;
        }
      }
      else if (chars[i] == '\'')
      {
        chars[i++] = ' ';
        while (i < chars.Length)
        {
          if (chars[i] == '\\' && i + 1 < chars.Length)
          {
            chars[i++] = ' ';
            chars[i++] = ' ';
            continue;
          }

          if (chars[i] == '\'')
          {
            chars[i++] = ' ';
            break;
          }

          if (chars[i] != '\n')
            chars[i] = ' ';
          i++;
        }
      }
      else
      {
        i++;
      }
    }

    return new string(chars);
  }

  [Fact]
  public void TheHierarchyLockIsTakenOnlyWhereTheTreeIsWritten()
  {
    // The tree is read and written in MapDb; a second writer taking the hierarchy lock elsewhere
    // would be a second lock order to reason about.
    var offenders = Sources()
      .Where(f => File.ReadAllText(f).Contains("AcquireHierarchyAsync", StringComparison.Ordinal))
      .Select(Path.GetFileName)
      .Where(name => name != "MapDb.cs" && name != MapLocksFile)
      .ToList();

    Assert.Empty(offenders);
  }

  [Fact]
  public void TheDemoSeederTakesTheMapLocksBeforeItWrites()
  {
    // The install writes the same object, state and alarm rows as the device path, and that path
    // takes both locks before its own writes. The seeder used to take them only when it reached
    // DeviceDiagramService.AttachAsync, by which time its transaction already held rows — the
    // reverse order, which deadlocked a bench install against the connectivity poller.
    var file = Sources().Single(f => Path.GetFileName(f) == "DemoSeeder.cs");
    var text = File.ReadAllText(file);

    // The helper itself must take the map's locks, not only the demo one: the install writes
    // object rows, so a demo lock alone leaves the reverse order in place.
    var helper = text.IndexOf("private async Task LockAsync", StringComparison.Ordinal);
    Assert.True(helper >= 0, "DemoSeeder.LockAsync not found");
    Assert.Contains("AcquireAllAsync", text[helper..], StringComparison.Ordinal);

    // And within the install, the call must come before the first map row is written.
    var start = text.IndexOf("public async Task<DemoReport> InstallAsync", StringComparison.Ordinal);
    var end = text.IndexOf("public async Task<DemoReport> RemoveAsync", StringComparison.Ordinal);
    Assert.True(start >= 0 && end > start, "DemoSeeder.InstallAsync not found");

    var install = text[start..end];
    var locks = install.IndexOf("LockAsync", StringComparison.Ordinal);
    var firstWrite = install.IndexOf("UpsertSpaceAsync", StringComparison.Ordinal);
    Assert.True(firstWrite >= 0, "DemoSeeder no longer writes spaces; update this test");
    Assert.True(locks >= 0 && locks < firstWrite,
      "DemoSeeder must take the map's locks before writing map rows");
  }
}
