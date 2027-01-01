using System.Collections.Generic;

namespace Igtap.Tas.Core.Search
{
    internal static class PausliftPolicy
    {
        // A search always begins with the game menu closed. Count edges, not held rows.
        internal static bool Balanced(IEnumerable<FrameInput> inputs, FrameInput previous)
        {
            bool open = false;
            foreach (var row in inputs)
            {
                if (row.Pressed(Buttons.Menu, previous)) open = !open;
                previous = row;
            }
            return !open;
        }
    }
}
