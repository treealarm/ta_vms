
using System.Collections.Generic;

namespace VmsMap.Domain
{
  public class SearchEventFilterDTO: SearchFilterDTO
  {
    // The journal's text search counts Unicode code points, the same unit the client uses; a
    // shorter non-empty search does not give the trigram index enough to work with.
    public const int MinSearchLength = 3;

    public List<string> objects { get; set; } = new List<string>();
    public bool images_only { get; set; } = false;
    public string? param0 { get; set; }
    public string? param1 { get; set; }
    public List<string> event_names { get; set; } = new List<string>();
    public string? search { get; set; }
  }
}
