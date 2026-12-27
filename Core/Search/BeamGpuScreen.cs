using System.Collections.Generic;

namespace Igtap.Tas.Core.Search
{
    internal readonly struct BeamGpuAnchor
    {
        internal readonly SearchState State;
        internal readonly SearchCheckpoint Goal;
        internal readonly int Frames;

        internal BeamGpuAnchor(SearchState state, SearchCheckpoint goal, int frames)
        {
            State = state;
            Goal = goal;
            Frames = frames;
        }
    }

    internal readonly struct BeamGpuProposal
    {
        internal readonly int Anchor;
        internal readonly FrameInput[] Inputs;

        internal BeamGpuProposal(int anchor, FrameInput[] inputs)
        {
            Anchor = anchor;
            Inputs = inputs;
        }
    }

    internal interface IBeamGpuScreen
    {
        string Status { get; }
        IReadOnlyList<BeamGpuProposal> Screen(SearchJob job, IReadOnlyList<BeamGpuAnchor> anchors, int seed, out int rollouts);
    }
}
