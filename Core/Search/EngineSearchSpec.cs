using System;
using System.IO;
using Igtap.Tas.Core.Simulation;

namespace Igtap.Tas.Core.Search
{
    // File identities only. Engine objects and live worker snapshots never
    // cross the process boundary or appear in a TAS/search JSON file.
    public sealed class EngineSearchSpec
    {
        public const string Backend="game-code-experimental-v1";
        public string TraceHash="", StartHash="", WorldHash="", AnimationHash="";

        // A new search exports one native sample at the selected cursor.
        // Previously exported jobs can still replay a complete trace from zero.
        public static bool ValidateStart(SearchJob job, SimulationTrace trace)
        {
            int frame = job.Options.StartFrame;
            bool snapshot = trace.StartFrame == frame && trace.Inputs.Count == 0;
            if (trace.Fps != job.Fps || trace.GameHash != job.GameHash || trace.AdvanceMode != "before-pacing" ||
                !trace.CaptureOrbs || !trace.CaptureMovers || !trace.CaptureSprings ||
                trace.Samples.Count != trace.Inputs.Count + 1 || trace.Samples[0].Phase != "start" ||
                trace.Samples[0].Frame != 0 || trace.Samples[0].Pu != 0 ||
                !snapshot && (trace.StartFrame != 0 || trace.Inputs.Count != frame))
                throw new InvalidDataException("Search requires a same-FPS native witness at the selected start frame.");
            if (snapshot && frame > 0)
            {
                var previous = job.Start.Previous;
                var captured = trace.Previous;
                if (trace.StartPhase != job.Start.Phase || !captured.ExactEdges ||
                    !Movie.Finite(captured.X) || !Movie.Finite(captured.Y) || Math.Abs(captured.X) > 1 || Math.Abs(captured.Y) > 1 ||
                    (((int)captured.Held | (int)captured.Press | (int)captured.Release) & ~63) != 0 ||
                    captured.X != previous.X || captured.Y != previous.Y || captured.Held != previous.Held ||
                    captured.Press != previous.Press || captured.Release != previous.Release || !previous.ExactEdges)
                    throw new InvalidDataException("The selected frame and snapshot disagree on input or physics timing.");
            }
            for (int i = 0; i < trace.Inputs.Count; i++)
                if (trace.Samples[i+1].Frame != i || trace.Samples[i+1].Phase != "frame-end")
                    throw new InvalidDataException("Incomplete legacy search frame sequence.");
            return snapshot;
        }
        public void Validate()
        {
            foreach(string hash in new[] {TraceHash,StartHash,WorldHash,AnimationHash})
            {
                byte[] bytes;
                try { bytes=Convert.FromBase64String(hash ?? ""); } catch(FormatException) { throw new InvalidDataException("Invalid engine capture hash."); }
                if(bytes.Length!=32) throw new InvalidDataException("Missing engine capture identity.");
            }
        }
    }
}
