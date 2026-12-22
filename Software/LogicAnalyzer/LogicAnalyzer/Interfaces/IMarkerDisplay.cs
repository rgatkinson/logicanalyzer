using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LogicAnalyzer.Interfaces
{
    internal interface IMarkerDisplay
    {
        int? UserMarker { get; }

        // The second marker, and the text on the time between the two (U9); null for none
        int? SecondUserMarker { get; }
        void SetUserMarkers(int? Marker, int? SecondMarker, string? Span);
    }
}
