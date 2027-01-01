using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Igtap.Tas.Core.Search
{
    public delegate SearchResult SearchAlgorithm(SearchJob job, Func<bool> cancel, Action<SearchResult> progress, Func<SearchJob, ISearchSimulation> factory);

    public static class CheckpointSearch
    {
        private sealed class Arrival
        {
            public SearchState State;
            public FrameInput[] Inputs;
            public MotionVector[] Path;
            public RouteMarker[] Markers;
            public double Rank, Lookahead, Nearest;
            public string BlockedBy;
        }

        public static SearchResult Run(SearchJob job, Func<bool> cancel, Action<SearchResult> progress,
            Func<SearchJob, ISearchSimulation> factory, SearchAlgorithm algorithm)
        {
            job.Validate();
            job.PausliftTrials = 0;
            job.WallclipTime = null;
            job.CrossingSeeds = null;
            var route = new CheckpointRoute(job.Options);
            factory ??= j => new StaticPlatformSimulation(j);
            bool Cancel() => cancel?.Invoke() == true;
            return job.Options.SecondsPerCheckpoint && !job.ImproveRoute
                ? SearchStages(job, route, Cancel, progress, factory, algorithm)
                : SearchSection(job, route, Cancel, progress, factory, algorithm);
        }

        private static SearchResult SearchSection(SearchJob job, CheckpointRoute route, Func<bool> cancel,
            Action<SearchResult> progress, Func<SearchJob, ISearchSimulation> factory, SearchAlgorithm algorithm)
        {
            job.Guide = GeometryGuide.Create(job, route);
            job.Routes = new SearchRoutes(route.Count);
            Arrival baseline = null;
            RouteCrossings crossings = null;
            if (job.ImproveRoute && !cancel())
            {
                var simulation = factory(job);
                baseline = Replay(simulation, route, Start(simulation, route), job.SeedInputs,
                    job.Options.Abilities, cancel, job.SeedInputs.Length, null, false, stopAtFinish: true);
                if (job.AvoidCrossings && !cancel())
                {
                    crossings = RouteCrossings.Find(baseline.Path);
                    job.CrossingSeeds = crossings.Shortcuts(baseline.Inputs, job.Start.Previous, job.Fps, baseline.Path, route);
                }
            }
            if (job.Options.UseWallclipTime)
            {
                var timer = Stopwatch.StartNew();
                job.WallclipTime = new WallclipTimeBudget(() => timer.Elapsed.TotalSeconds, job.Options.Seconds, route.Count);
            }
            var result = algorithm(job, cancel, progress, factory);
            if (crossings != null)
            {
                result.SelectedCrossings = crossings.Count;
                result.CrossingEdits = job.CrossingSeeds.Count;
                result.CrossingScanLimited = crossings.Limited;
                job.CrossingSeeds = null;
            }
            bool completeBaseline = baseline != null && route.Finished(baseline.State) && baseline.Inputs.Length > 0;
            result.ImprovementBaselineFrames = completeBaseline ? baseline.Inputs.Length : 0;
            bool kept = completeBaseline &&
                (result.Inputs.Length == 0 || result.Inputs.Length >= baseline.Inputs.Length);
            if (kept)
            {
                result.Inputs = baseline.Inputs;
                result.Path = baseline.Path;
                result.BestFrames = baseline.Inputs.Length;
                if (job.Options.UseAutomaticFrames) result.ActiveFrameLimit = result.BestFrames;
                result.BestScore = baseline.Inputs.Length;
                result.CheckpointsReached = route.Count;
                result.NearestDistance = 0;
                if (!cancel()) result.Status = "Selected route retained";
                result.Message = "The selected route remains the fastest found in this pass. Verify it in game before using it.";
            }
            else if (baseline != null && result.Inputs.Length > 0)
            {
                result.Message = completeBaseline
                    ? $"Found a candidate {baseline.Inputs.Length - result.Inputs.Length} frames faster. Verify it in game before using it."
                    : "Found a complete route from the selected partial run. Verify it in game before using it.";
            }
            result.Routes = CollectPreviews(job, route, factory, cancel, result, job.Routes, retained: baseline, preserveSeed: true);
            progress?.Invoke(result.Copy());
            return result;
        }

        private static SearchResult SearchStages(SearchJob job, CheckpointRoute route, Func<bool> cancel,
            Action<SearchResult> progress, Func<SearchJob, ISearchSimulation> factory, SearchAlgorithm algorithm)
        {
            var clock = Stopwatch.StartNew();
            var first = Start(factory(job), route);
            var frontier = new[] { first };
            var previews = new SearchRoutes(route.Count);
            var result = new SearchResult { JobId = job.Id, MovieHash = job.MovieHash, Simulator = job.Simulator,
                Algorithm = job.Options.Mode, CheckpointCount = route.Count, Status = "Checkpoint search",
                Scheduling = job.Options.ExperimentalWorkStealing ? "experimental work stealing" : "affinity" };
            var incumbent = first;
            int attempt = 0;
            for (int target = first.State.Checkpoint; target < route.Count && !cancel(); target++)
            {
                var timer = Stopwatch.StartNew();
                var next = frontier.Where(a => a.State.Checkpoint > target).ToList();
                var pending = frontier.Where(a => a.State.Checkpoint == target && a.Inputs.Length < job.Options.FrameLimit).ToArray();
                var stageRuns = new List<(Arrival Start, SearchResult Best, SearchRoutes.Route[] Runs)>();
                int stageExtra = 0;
                bool reachedTarget = next.Count > 0;
                result.StageWallclipExtraSeconds = 0;
                result.EstimatedFrames = result.ActiveFrameLimit = 0;
                GeometryGuide guide = null;
                var objectiveRoute = new CheckpointRoute(new SearchOptions { Checkpoints = new[] { route[target] } });

                for (int branch = 0; branch < pending.Length && !cancel(); branch++)
                {
                    var parent = pending[branch];
                    double elapsed = timer.Elapsed.TotalSeconds;
                    double deadline = elapsed + Math.Max(0, job.Options.Seconds + stageExtra - elapsed) / (pending.Length - branch);
                    var overtime = job.Options.UseWallclipTime && stageExtra == 0 && !reachedTarget && deadline > elapsed
                        ? new WallclipTimeBudget(() => timer.Elapsed.TotalSeconds, deadline, 1)
                        : null;
                    bool Stop() => cancel() || (overtime?.Expired() ?? timer.Elapsed.TotalSeconds >= deadline);
                    if (Stop()) break;
                    var stage = ConfigureStage(job, route, target, parent, Math.Max(1, (int)Math.Ceiling(deadline - timer.Elapsed.TotalSeconds)),
                        unchecked(job.Options.Seed + attempt++ * 7919), Stop);
                    if (stage == null) continue;
                    stage.WallclipTime = overtime;
                    stage.Guide = guide ??= GeometryGuide.Create(stage, objectiveRoute);
                    int previousExpansions = result.FrameExpansions;
                    void ShowBudget(SearchResult report, SearchResult source)
                    {
                        if (source == null || source.EstimatedFrames == 0) return;
                        report.EstimatedFrames = parent.Inputs.Length + source.EstimatedFrames;
                        report.ActiveFrameLimit = parent.Inputs.Length + source.ActiveFrameLimit;
                        report.FrameExpansions = previousExpansions + source.FrameExpansions;
                        report.Depth = Math.Max(result.Depth, parent.Inputs.Length + source.Depth);
                    }
                    SearchResult latest = null, trial = null;
                    void Observe(SearchResult update)
                    {
                        latest = update.Copy();
                        var report = result.Copy();
                        Add(report, update);
                        report.Seconds = clock.Elapsed.TotalSeconds; report.StageSeconds = timer.Elapsed.TotalSeconds;
                        report.WallclipExtraSeconds += overtime?.AddedSeconds ?? 0;
                        report.StageWallclipExtraSeconds = stageExtra + (overtime?.AddedSeconds ?? 0);
                        report.CheckpointsReached = incumbent.State.Checkpoint; report.ActiveCheckpoint = target + 1;
                        report.CommittedFrames = incumbent.Inputs.Length; report.StageBestFrames = update.BestFrames;
                        report.Depth = parent.Inputs.Length + update.Depth; report.NearestDistance = update.NearestDistance;
                        ShowBudget(report, update);
                        report.BestScore = update.BestScore; report.LookaheadDistance = update.LookaheadDistance;
                        report.Message = $"Checkpoint {target + 1} / {route.Count} · arrival {branch + 1} / {pending.Length}";
                        progress?.Invoke(report);
                    }
                    try { trial = algorithm(stage, Stop, Observe, factory); }
                    catch (OperationCanceledException) when (Stop()) { trial = latest; }
                    catch (AggregateException error) when (Stop() && error.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
                    { trial = latest; }
                    if (trial != null) Add(result, trial);
                    ShowBudget(result, trial);
                    int extra = overtime?.AddedSeconds ?? 0;
                    stageExtra += extra;
                    result.WallclipExtraSeconds += extra;
                    result.StageWallclipExtraSeconds = stageExtra;
                    var runs = stage.Routes.Snapshot();
                    reachedTarget |= trial?.Inputs.Length > 0 || runs.Any(run => run.Checkpoints > 0);
                    stageRuns.Add((parent, trial, runs));
                }

                if (cancel()) break;
                if (stageRuns.Count > 0)
                {
                    // This world owns all reconstructed checkpoint histories. Worker
                    // snapshots are never shared across the simulation instances.
                    var simulation = factory(job);
                    foreach (var (parent, best, runs) in stageRuns)
                    {
                        if (cancel()) break;
                        int kept = 0;
                        if (best?.Inputs.Length > 0)
                        {
                            double rank = best.BestScore == double.MaxValue ? best.Inputs.Length : best.BestScore;
                            AddArrival(best.Inputs, rank, best.LookaheadDistance);
                        }
                        foreach (var run in runs)
                        {
                            if (cancel()) break;
                            if (best?.Inputs.Length > 0 && run.Inputs.SequenceEqual(best.Inputs)) continue;
                            int checkpoints = parent.State.Checkpoint + run.Checkpoints;
                            int totalFrames = parent.Inputs.Length + run.Frames;
                            double rank = parent.Inputs.Length + run.Rank;
                            if (previews.MayKeep(checkpoints, run.Distance, totalFrames, rank))
                                previews.Offer(checkpoints, run.Distance, totalFrames, rank, run.Key,
                                    () => parent.Inputs.Concat(run.Inputs).ToArray(), blockedBy: run.BlockedBy);
                            if (kept < job.Options.CheckpointArrivals && run.Checkpoints > 0)
                                AddArrival(run.Inputs, run.Rank, double.MaxValue);
                        }

                        void AddArrival(FrameInput[] inputs, double rank, double lookahead)
                        {
                            var end = Replay(simulation, route, parent, inputs, job.Options.Abilities, cancel, rank, null, true);
                            if (end.State.MenuOpen) return;
                            end.Lookahead = lookahead;
                            var key = SearchRoutes.ArrivalKey.From(end.State);
                            previews.Offer(end.State.Checkpoint, route.DistanceToNext(end.State.Checkpoint, end.State.Player.Position),
                                end.Inputs.Length, end.Rank, key, () => end.Inputs);
                            if (end.State.Checkpoint <= target) return;
                            if (next.Any(a => a.State.Checkpoint == end.State.Checkpoint &&
                                SearchRoutes.ArrivalKey.From(a.State).Equals(key) && a.Rank <= end.Rank)) return;
                            next.Add(end); kept++;
                        }
                    }
                }
                if (cancel()) break;
                frontier = next.OrderByDescending(a => a.State.Checkpoint)
                    .ThenBy(a => a.State.Checkpoint == route.Count ? a.Inputs.Length : a.Rank)
                    .ThenBy(a => a.Inputs.Length).GroupBy(a => (a.State.Checkpoint, SearchRoutes.ArrivalKey.From(a.State)))
                    .Select(group => group.First()).Take(job.Options.CheckpointArrivals).ToArray();
                if (frontier.Length == 0) { result.Status = $"Checkpoint {target + 1} not reached"; break; }

                incumbent = frontier[0];
                result.StageSeconds = timer.Elapsed.TotalSeconds; result.StageBestFrames = incumbent.Inputs.Length;
                result.CheckpointsReached = incumbent.State.Checkpoint; result.ActiveCheckpoint = Math.Min(route.Count, target + 2);
                result.CommittedFrames = incumbent.Inputs.Length; result.BestScore = incumbent.Rank; result.LookaheadDistance = incumbent.Lookahead;
                result.Message = $"Keeping {frontier.Length} arrival{(frontier.Length == 1 ? "" : "s")}.";
                progress?.Invoke(result.Copy());
            }
            bool success = route.Finished(incumbent.State);
            result.Seconds = clock.Elapsed.TotalSeconds; result.Finished = true;
            result.Depth = job.Options.UseAutomaticFrames ? Math.Max(result.Depth, incumbent.Inputs.Length) : incumbent.Inputs.Length;
            result.CheckpointsReached = incumbent.State.Checkpoint; result.CommittedFrames = incumbent.Inputs.Length;
            result.NearestDistance = route.Remaining(incumbent.State);
            result.Path = incumbent.Path;
            if (success)
            {
                result.ActiveCheckpoint = 0;
                result.Status = incumbent.Inputs.Length == 0 ? "Already at goal" : "Checkpoint route found";
                result.Inputs = incumbent.Inputs; result.BestFrames = incumbent.Inputs.Length;
                if (job.Options.UseAutomaticFrames) result.ActiveFrameLimit = result.BestFrames;
                result.Message = "Section complete. Verify the candidate in game before accepting.";
            }
            else
            {
                if (cancel()) result.Status = "Cancelled";
                result.Message = $"{incumbent.State.Checkpoint} / {route.Count} checkpoints reached. Select a route on the checkpoint map to inspect it.";
            }
            result.Routes = CollectPreviews(job, route, factory, cancel, result, previews, retained: incumbent);
            progress?.Invoke(result.Copy());
            return result;
        }

        private static SearchRoutePreview[] CollectPreviews(SearchJob job, CheckpointRoute route,
            Func<SearchJob, ISearchSimulation> factory, Func<bool> cancel, SearchResult result, SearchRoutes runs, Arrival retained = null, bool preserveSeed = false)
        {
            var previews = new List<SearchRoutePreview>();
            var candidates = runs.Snapshot();
            // Collect motion events only on the final replay of displayed routes,
            // outside worker expansion and checkpoint scoring.
            RouteMarker[] winnerMarkers = Array.Empty<RouteMarker>();
            if ((candidates.Length > 0 || result.Inputs.Length > 0 || retained?.Inputs.Length > 0) && !cancel())
            {
                var simulation = factory(job);
                var start = Start(simulation, route);
                if (result.Inputs.Length > 0)
                    winnerMarkers = Replay(simulation, route, start, result.Inputs, job.Options.Abilities, cancel,
                        0, null, false, mark: true).Markers;
                if (retained?.Inputs.Length > 0 && !retained.Inputs.SequenceEqual(result.Inputs))
                    retained.Markers = Replay(simulation, route, start, retained.Inputs, job.Options.Abilities, cancel,
                        0, null, false, mark: true).Markers;
                foreach (var run in candidates)
                {
                    if (cancel()) break;
                    if (result.Inputs.Length > 0 && run.Inputs.SequenceEqual(result.Inputs)) continue;
                    var end = Replay(simulation, route, start, run.Inputs, job.Options.Abilities, cancel, run.Rank, run.BlockedBy, false, mark: true);
                    if (end.State.MenuOpen) continue;
                    var preview = Preview(end);
                    preview.Markers = end.Markers;
                    previews.Add(preview);
                }
            }
            SearchRoutePreview seed = null;
            if (retained?.Inputs.Length > 0 && !retained.State.MenuOpen && !retained.Inputs.SequenceEqual(result.Inputs))
            {
                var previous = Preview(retained);
                previous.Markers = retained.Markers ?? Array.Empty<RouteMarker>();
                if (preserveSeed) { previous.SelectedSeed = true; seed = previous; }
                else if (!previews.Any(p => p.Inputs.SequenceEqual(retained.Inputs))) previews.Add(previous);
            }
            if (result.SelectedCrossings.HasValue && result.Inputs.Length > 0 && !cancel())
            {
                // Use the full replay paths, before map thumbnails are sampled.
                // Never replace a completed selection for a cosmetic tie.
                var best = RouteCrossings.Find(result.Path);
                if (result.ImprovementBaselineFrames == 0 || result.BestFrames < result.ImprovementBaselineFrames)
                {
                    for (int i = 0; i < previews.Count && best.Count > 0 && !best.Limited && !cancel(); i++)
                    {
                        var other = previews[i];
                        if (other.Checkpoints != route.Count || other.Frames != result.BestFrames || other.BlockedBy != null) continue;
                        if (route[route.Count-1].Gate == null && route.Advance(route.Count-1, other.Path[other.Path.Length-1]) != route.Count) continue;
                        var scan = RouteCrossings.Find(other.Path);
                        if (scan.Limited || scan.Count >= best.Count) continue;
                        previews[i] = SearchRoutes.Preview(result.Path, route.Count, 0, result.BestFrames, false, inputs: result.Inputs);
                        previews[i].Markers = winnerMarkers;
                        result.Inputs = other.Inputs;
                        result.Path = other.Path;
                        winnerMarkers = other.Markers;
                        best = scan;
                    }
                }
                result.ResultCrossings = best.Count;
                result.CrossingScanLimited |= best.Limited;
            }
            var routes = SearchRoutes.Previews(result, route, previews, seed);
            if (routes.Length > 0 && routes[0].Winner) routes[0].Markers = winnerMarkers;
            return routes;
        }

        private static SearchJob ConfigureStage(SearchJob job, CheckpointRoute route, int target, Arrival parent, int seconds, int seed, Func<bool> stop)
        {
            int remaining = job.Options.FrameLimit - parent.Inputs.Length;
            var stage = job.CopyForSearch();
            stage.Start = parent.State.Copy(); stage.Start.Checkpoint = 0;
            stage.Options.SecondsPerCheckpoint = false; stage.Options.UseCheckpointLookahead = false; stage.Options.UseFrameTarget = false;
            stage.Options.Horizon = remaining; stage.Options.Seconds = seconds; stage.Options.Seed = seed;
            stage.Options.SectionFramesLeft = remaining;
            if (stage.Options.Mode == "chain")
            {
                var actions = InputChain.Parse(job.Options.Chain, job.Options.Abilities, job.Options.FrameLimit);
                if (actions.Sum(a => a.Minimum) > remaining) return null;
                stage.Options.Chain = string.Join(";", job.Options.Chain.Split(';').Select((part, i) =>
                    part.Split(':')[0] + ":" + actions[i].Minimum + "-" + Math.Min(actions[i].Maximum, remaining)));
            }
            var goal = route[target];
            stage.Options.Checkpoints = new[] { goal.Copy() };
            stage.Options.GoalSet = true; stage.Options.GoalX = goal.X; stage.Options.GoalY = goal.Y; stage.Options.GoalRadius = goal.Radius;
            stage.SeedInputs = job.SeedInputs.Skip(parent.Inputs.Length).Take(remaining).ToArray();
            stage.Routes = new SearchRoutes(1); stage.CollectArrivals = job.Options.CheckpointArrivals > 1;
            stage.Objective = new CheckpointSearchObjective {
                Next = target + 1 < route.Count ? route[target + 1].Copy() : null,
                MaintainMomentum = job.Options.MaintainMomentum,
                LookaheadFrames = job.Options.UseCheckpointLookahead ? job.Options.CheckpointLookaheadFrames : 0, RemainingFrames = remaining,
                PixelsPerFrame = Math.Max(.05f, job.Parameters.RunSpeed * 10 / job.Fps), Stop = stop
            };
            return stage;
        }

        private static Arrival Start(ISearchSimulation simulation, CheckpointRoute route)
        {
            var state = simulation.State.Copy();
            state.Checkpoint = route.AdvanceState(0, state);
            return new Arrival { State = state, Inputs = Array.Empty<FrameInput>(), Path = new[] { state.Player.Position },
                Nearest = route.DistanceToNext(state.Checkpoint, state.Player.Position) };
        }

        private static Arrival Replay(ISearchSimulation simulation, CheckpointRoute route, Arrival start,
            FrameInput[] rows, SearchAbilities allowed, Func<bool> cancel, double rank, string blocked, bool stopAtNext, bool stopAtFinish = false, bool mark = false)
        {
            simulation.Restore(start.State);
            var path = new List<MotionVector>(start.Path);
            int progress = start.State.Checkpoint, used = 0;
            double nearest = start.Nearest;
            SearchState state = start.State;
            var markers = mark ? new RouteMarkers(RouteSample.From(state)) : null;
            long pus = state.Pus;
            foreach (var input in rows)
            {
                if (cancel()) break;
                var previous = route.HasForbiddenZones ? state.Copy() : state;
                if (!simulation.Step(input, allowed, out var reason)) { state = previous; blocked = reason ?? blocked; break; }
                reason = route.BlockedBy(path[path.Count - 1], simulation.State.Player.Position);
                if (reason != null) { state = previous; blocked = reason; break; }
                used++; state = simulation.State;
                markers?.Observe(used, RouteSample.From(state), (int)(state.Pus - pus));
                pus = state.Pus;
                path.Add(state.Player.Position);
                int next = route.AdvanceState(progress, state);
                if (next != progress) { progress = next; nearest = double.MaxValue; }
                nearest = Math.Min(nearest, route.DistanceToNext(progress, state.Player.Position));
                if (!state.MenuOpen && (stopAtNext && progress > start.State.Checkpoint || stopAtFinish && progress == route.Count)) break;
            }
            var end = state.Copy(); end.Checkpoint = progress;
            return new Arrival { State = end, Inputs = start.Inputs.Concat(rows.Take(used)).ToArray(), Path = path.ToArray(),
                Rank = start.Inputs.Length + rank, BlockedBy = blocked, Markers = markers?.Finish(), Nearest = nearest };
        }

        private static SearchRoutePreview Preview(Arrival end) =>
            SearchRoutes.Preview(end.Path, end.State.Checkpoint, end.Nearest, end.Inputs.Length, false, end.BlockedBy, end.Inputs);

        private static void Add(SearchResult target, SearchResult stage)
        {
            target.Evaluated += stage.Evaluated; target.SimulatedFrames += stage.SimulatedFrames; target.Pus += stage.Pus; target.Unsupported += stage.Unsupported;
            target.Reached += stage.Reached; target.ArchiveCells += stage.ArchiveCells; target.Splices += stage.Splices; target.Refinements += stage.Refinements;
            target.PlateauDrifts += stage.PlateauDrifts; target.ChainCombinations = Math.Max(target.ChainCombinations, stage.ChainCombinations);
            target.WaveTiesBehind += stage.WaveTiesBehind; target.WaveShifts += stage.WaveShifts;
            target.StateHits += stage.StateHits; target.StateReplays += stage.StateReplays; target.ReplayFrames += stage.ReplayFrames; target.CacheBytes = Math.Max(target.CacheBytes, stage.CacheBytes);
            target.LookaheadSimulatedFrames += stage.LookaheadSimulatedFrames; target.WorkerTasks += stage.WorkerTasks; target.StolenTasks += stage.StolenTasks;
            target.GpuRollouts += stage.GpuRollouts; target.GpuProposals += stage.GpuProposals; target.WallclipTrials += stage.WallclipTrials;
            target.PausliftTrials += stage.PausliftTrials;
            if (!string.IsNullOrEmpty(stage.GpuStatus)) target.GpuStatus = stage.GpuStatus;
            target.BlockedExamples = target.BlockedExamples.Concat(stage.BlockedExamples).Distinct().Take(8).ToArray();
        }
    }
}
