using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Igtap.Tas.Core.Search
{
    // Archive labels preserve diversity; they are not exact-state equivalence.
    public sealed partial class SectionSearch
    {
        private sealed class Node
        {
            internal Node Parent;
            internal SearchState State;
            internal FrameInput Input;
            internal FrameInput[] Rows;
            internal MotionVector[] Positions;
            internal int Duration, Depth, Owner;
            internal long Id;
            internal double Score;
            internal double GoalScore=double.MaxValue,GoalDistance;
            internal string BlockedBy;
            internal bool PreviewOnly;
        }
        private sealed class Route
        {
            internal Node End;
            internal FrameInput[] Inputs;
            internal MotionVector[] Path;
            internal RouteCrossings Crossings;
            internal Node[] Nodes;
            internal (int Start, int Length)[] Holds;
        }
        private sealed class Batch
        {
            internal readonly List<Node> Nodes = new List<Node>();
            internal readonly List<string> Reasons = new List<string>();
            internal long Frames, Pus, Evaluated, Unsupported;
            internal long LookaheadFrames, WallclipTrials;
        }
        private sealed class Candidate
        {
            internal FrameInput[] Inputs;
            internal Node Resume;
            internal bool Splice;
            internal int FirstFrame;
        }
        public SearchResult Run(SearchJob job, Func<bool> cancel, Action<SearchResult> progress,
            Func<SearchJob, ISearchSimulation> factory = null) => Run(job, cancel, progress, factory, null);

        internal SearchResult Run(SearchJob job, Func<bool> cancel, Action<SearchResult> progress,
            Func<SearchJob, ISearchSimulation> factory, IBeamGpuScreen gpu)
        {
            job.Validate();
            if (job.Options.Mode == "wave") throw new NotSupportedException("Use Wave search for this search mode.");
            if (factory == null && job.Simulator != SearchJob.Backend) throw new NotSupportedException("A game-code search requires its prepared engine host.");
            return new Runner(job, cancel, progress, factory ?? (j => new StaticPlatformSimulation(j)), job.Options.GpuAssist ? gpu : null).Run();
        }
        private sealed class Runner
        {
            private readonly SearchJob _job;
            private readonly SearchOptions _options;
            private readonly Func<bool> _cancel;
            private readonly Action<SearchResult> _progress;
            private readonly Func<SearchJob, ISearchSimulation> _factory;
            private readonly IBeamGpuScreen _gpu;
            private Task<GpuBatch> _pendingGpu;
            private sealed class GpuBatch
            {
                internal Node[] Sources;
                internal IReadOnlyList<BeamGpuProposal> Proposals;
                internal int Rollouts;
            }
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly FrameInput[] _actions;
            private readonly Random _random;
            private readonly SearchResult _result;
            private readonly List<string> _reasons = new List<string>();
            private readonly List<Route> _plateaus = new List<Route>();
            private Archive _archive;
            private readonly CheckpointRoute _route;
            private readonly GeometryGuide _guide;
            private BeamWorkers _workers;
            private Node _root;
            private Route _best;
            private long _nextId, _frames, _pus;
            private double _lastPublish = -1;
            private int _round, _mutationSerial, _refinementStalls;
            private readonly AdaptiveFrameBudget _budget;
            private int FrameWindow => _budget?.Limit ?? _options.FrameLimit;
            internal Runner(SearchJob job, Func<bool> cancel, Action<SearchResult> progress, Func<SearchJob, ISearchSimulation> factory,
                IBeamGpuScreen gpu)
            {
                _job = job; _options = job.Options; _cancel = cancel; _progress = progress; _factory = factory;
                _gpu = gpu;
                _route=new CheckpointRoute(_options);
                _guide = job.Guide ?? GeometryGuide.Create(job, _route);
                _budget = AdaptiveFrameBudget.Create(job, _route, _guide);
                _actions = Actions(_options.Abilities).ToArray(); _random = new Random(_options.Seed);
                _result = new SearchResult { JobId = job.Id, MovieHash = job.MovieHash, Simulator = job.Simulator, Algorithm = "beam",
                    Scheduling = _options.ExperimentalWorkStealing ? "experimental work stealing" : "affinity",
                    Status = "Searching beam", Message = "Archive-guided external search; native verification required." };
            }
            private bool TimeIsUp() => _job.WallclipTime?.Expired() ?? _clock.Elapsed.TotalSeconds >= _options.Seconds;
            private bool Stop() => _cancel?.Invoke() == true || TimeIsUp();
            private bool AtGoal(SearchState state) => state.Checkpoint==_route.Count;
            private bool ExtendingArrivals => _job.CollectArrivals || _job.Objective?.HasLookahead == true;
            internal SearchResult Run()
            {
                _root = new Node { State = _job.Start.Copy(), Owner = 0 };
                _root.State.Checkpoint=_route.AdvanceState(0,_root.State);
                _job.WallclipTime?.Reached(_root.State.Checkpoint);
                _result.CheckpointsReached=_root.State.Checkpoint;
                _archive = new Archive(_job);
                if (Stop()) return Finish();
                if (AtGoal(_root.State))
                { _result.Status = "Already at goal"; _result.Message = "The selected start already meets this goal."; Publish(true); return _result; }
                using (_workers = new BeamWorkers(_options.Workers, () => new RouteSearchSimulation(_factory(_job),_route)))
                try
                {
                    _workers.RunAll(worker => {
                        var sim = worker.Sim; var start=_job.Start.Copy();start.Checkpoint=_route.AdvanceState(0,sim.State);sim.Restore(start);
                        if (worker.Index == 0) _root.State = sim.State.Copy();
                        (sim as IBranchSearchSimulation)?.CaptureBranch();
                    });
                    _root.Score = Score(_root.State, 0,_route,_guide,_options.MaintainMomentum); _archive.Offer(_root);
                    if (!Stop() && _job.SeedInputs.Length > 0)
                    {
                        var seed = FilterSeed(_job.SeedInputs.Take(FrameWindow).ToArray(), _options);
                        Batch batch = null;
                        _workers.Run(0, worker => batch = Evaluate(worker, new Candidate { Inputs = seed, Resume = _root }, true));
                        Consume(batch);
                        if (_job.CrossingSeeds?.Count > 0 && !Stop())
                        {
                            var cuts = _job.CrossingSeeds.Select(rows => new Candidate {
                                Inputs = FilterSeed(rows, _options), Resume = _root, Splice = rows.Length < seed.Length
                            }).ToList();
                            EvaluateRefinements(cuts);
                        }
                    }
                    Publish(false);
                    if (_best != null && !Stop()) Refine();
                    while (!Stop())
                    {
                        int limit = ExtendingArrivals ? FrameWindow + 1 : _best?.Inputs.Length ?? FrameWindow + 1;
                        int parentBudget = _best == null ? _options.Workers * 8 : _options.Workers * 2;
                        // When progress stalls, give rarely explored cells an extra turn.
                        int strategy = _budget?.Stalled == true && _round % 4 == 0 ? 1 : _round;
                        var parents = _archive.Select(Math.Min(_options.BeamWidth, Math.Max(4, parentBudget)), strategy, limit, _best != null);
                        if (_gpu != null && _options.GpuSearch)
                            PumpGpu(parents.Count != 0 ? parents : (IEnumerable<Node>)new[] { _root });
                        if (parents.Count == 0)
                        {
                            // An exhausted frontier or a local minimum is not
                            // an exhausted time budget. Keep mutating the best
                            // route, and explore mixed controls from retained
                            // states when refinement stalls.
                            bool refined = _best != null && Refine();
                            if (!Stop() && (!refined || _refinementStalls >= 192))
                            { Explore(); _refinementStalls = 0; }
                            _round++; Publish(false); continue;
                        }
                        Expand(parents);
                        if (_gpu != null && !_options.GpuSearch && _round % 3 == 0 && !Stop()) ExploreGpu(parents);
                        _round++;
                        if (_best != null && !Stop()) Refine();
                        if (_round % 4 == 0 && !Stop()) Explore();
                        Publish(false);
                    }
                }
                catch (OperationCanceledException) when (Stop()) { }
                finally
                {
                    // A checkpoint stage can reuse the same device with a new
                    // goal. Never apply a late result to the next start.
                    if (_pendingGpu != null) _result.GpuRollouts += _pendingGpu.GetAwaiter().GetResult().Rollouts;
                    CaptureCacheStatistics();
                }
                return Finish();
            }
            private SearchResult Finish()
            {
                _result.Status = _cancel?.Invoke() == true ? "Cancelled" : _best != null ? "Candidate found" :
                    TimeIsUp() ? "Budget reached" : "No candidate";
                _result.Message = _best != null ? "Unverified candidate. Verify in game before accepting. Search was heuristic, not exhaustive." :
                    "No solution found within these limits. Unsupported world interactions stop individual rollouts.";
                if (_best == null && _reasons.Count > 0) _result.Message += " " + _reasons[0];
                Publish(true); return _result;
            }
            private void CaptureCacheStatistics()
            {
                long hits = 0, replays = 0, replayFrames = 0, bytes = 0, replayPus = 0;
                if (_workers != null)
                foreach (var worker in _workers.Items)
                    if (worker.Simulation is IBranchSearchSimulation cached)
                    { var s = cached.CacheStatistics; hits += s.Hits; replays += s.Replays; replayFrames += s.ReplayFrames; bytes += s.Bytes; replayPus += s.ReplayPus; }
                _result.StateHits = hits; _result.StateReplays = replays; _result.ReplayFrames = replayFrames; _result.CacheBytes = bytes;
                _result.Pus = _pus + replayPus;
            }
            private void Publish(bool done)
            {
                if (!done && _clock.Elapsed.TotalSeconds - _lastPublish < .15) return;
                CaptureCacheStatistics(); _result.SimulatedFrames = _frames + _result.ReplayFrames;
                _result.Seconds = _clock.Elapsed.TotalSeconds; _result.Finished = done;
                _result.WallclipExtraSeconds = _job.WallclipTime?.AddedSeconds ?? 0;
                _result.PausliftTrials = System.Threading.Interlocked.Read(ref _job.PausliftTrials);
                _result.ArchiveCells = _archive?.Cells ?? 0; _result.BlockedExamples = _reasons.ToArray();
                _result.CheckpointCount=_route.Count;
                if (_options.GpuAssist) _result.GpuStatus = _gpu?.Status ?? "CPU fallback. GPU screening is unavailable.";
                if (!done && _best != null)
                { _result.Status = "Improving Beam route"; _result.Message = "Reducing route frames and exploring alternatives for the remaining search budget. Native verification required."; }
                if (_best != null) { _result.BestFrames = _best.Inputs.Length; _result.Inputs = _best.Inputs; _result.Path = _best.Path;_result.BestScore=_best.End.GoalScore;_result.LookaheadDistance=_best.End.GoalDistance; }
                _budget?.Report(_result);
                _progress?.Invoke(_result.Copy()); _lastPublish = _result.Seconds;
            }
            private void Consume(Batch batch)
            {
                if (batch == null) return;
                _frames += batch.Frames; _pus += batch.Pus; _result.Evaluated += batch.Evaluated; _result.Unsupported += batch.Unsupported;
                _result.WallclipTrials += batch.WallclipTrials;
                _result.LookaheadSimulatedFrames+=batch.LookaheadFrames;
                foreach (string reason in batch.Reasons) if (_reasons.Count < 8 && !_reasons.Contains(reason)) _reasons.Add(reason);
                foreach (var node in batch.Nodes)
                {
                    int reached = node.State.Checkpoint;
                    double distance = _route.DistanceToNext(reached, node.State.Player.Position);
                    double rank = node.GoalScore == double.MaxValue ? node.Depth : node.GoalScore;
                    if (_job.Routes?.MayKeep(reached, distance, node.Depth, rank) == true)
                        _job.Routes.Offer(reached, distance, node.Depth, rank, SearchRoutes.ArrivalKey.From(node.State),
                            () => BuildRoute(node).Inputs, blockedBy: node.BlockedBy);
                    if (node.PreviewOnly) continue;
                    node.Id = ++_nextId; node.Score = Score(node.State, node.Depth,_route,_guide,_options.MaintainMomentum);
                    _result.Depth = Math.Max(_result.Depth, node.Depth);
                    _result.CheckpointsReached=Math.Max(_result.CheckpointsReached,node.State.Checkpoint);
                    _result.NearestDistance = Math.Min(_result.NearestDistance, Distance(_route, node.State));
                    if (AtGoal(node.State))
                    {
                        _budget?.Found(node.Depth);
                        _result.Reached++;
                        if (_best == null || node.GoalScore<_best.End.GoalScore || node.GoalScore==_best.End.GoalScore&&node.Depth < _best.Inputs.Length)
                        { _best = BuildRoute(node); _plateaus.Clear(); _plateaus.Add(_best); _mutationSerial = 0; _refinementStalls = 0; }
                        else if (node.GoalScore==_best.End.GoalScore&&node.Depth == _best.Inputs.Length && _plateaus.Count < 4)
                        {
                            var route = BuildRoute(node);
                            if (!_plateaus.Any(p => SameRows(p.Inputs, route.Inputs))) _plateaus.Add(route);
                        }
                    }
                    else
                    {
                        _budget?.Observe(node.Depth, reached, distance);
                        _archive.Offer(node);
                    }
                }
            }
            private void Expand(List<Node> parents)
            {
                var groups = Partition(parents); var output = new Batch[parents.Count];
                Func<bool> stop = Stop;
                int bestDepth = ExtendingArrivals ? FrameWindow : _best?.Inputs.Length ?? FrameWindow;
                _result.StolenTasks += _workers.RunTasks(groups,_options.ExperimentalWorkStealing,(worker,index) => {
                    {
                        if (Stop()) return;
                        var parent = parents[index]; var sim = worker.Sim; sim.Restore(parent.State);
                        var fast = sim as IBranchSearchSimulation; object branch = fast?.CaptureBranch();
                        var saved = fast == null ? sim.State.Copy() : null;
                        var batch = new Batch(); output[index] = batch;
                        int maximum = Math.Min(FrameWindow, bestDepth) - parent.Depth;
                        if (MomentumPolicy.CanTryLaunch(_options) &&
                            sim is RouteSearchSimulation { Momentum: { } momentum })
                        {
                            var trials = momentum.MomentumInputs(maximum, _route.Next(parent.State.Checkpoint), parent == _root && _round == 0, stop);
                            foreach (var rows in trials)
                            {
                                if (Stop()) break;
                                Evaluate(worker, new Candidate { Inputs = rows, Resume = parent, FirstFrame = parent.Depth }, true, batch);
                            }
                            if ((_options.TryWallclips || _options.TryPauslifts) && trials.Length != 0) sim.Restore(parent.State);
                        }
                        if (parent.State.Player.Grounded && sim is RouteSearchSimulation { Boxes: { } boxes } &&
                            (_options.Abilities & SearchAbilities.Jump) != 0 && !parent.State.Previous.Down(Buttons.Jump) &&
                            maximum > _job.Fps / 3 && (parent == _root || parent.State.Pus % 5 == 0))
                        {
                            var goal = _route.Next(parent.State.Checkpoint);
                            if (boxes.TryBox(goal.X, out var box))
                            {
                                // Keep normal expansion too. Jump height, push duration and
                                // the takeoff frame all change the landing on a moving box.
                                int patterns = box.Patterns(parent.State, _options.Abilities);
                                int trials = parent == _root ? patterns : 1;
                                for (int i = 0; i < trials && !Stop(); i++)
                                {
                                    int pattern = trials == 1 ? (int)(parent.State.Pus / 5 % patterns) : i;
                                    var approach = new BoxApproach(boxes, box, parent.State.Pus, pattern);
                                    Evaluate(worker, new Candidate { Resume = parent, FirstFrame = parent.Depth }, true, batch,
                                        box: approach, boxFrames: Math.Min(maximum, _job.Fps * 2));
                                }
                                if (_options.TryWallclips || _options.TryPauslifts) sim.Restore(parent.State);
                            }
                        }
                        if (_options.TryPauslifts && sim is RouteSearchSimulation { Pauslifts: { } lifts })
                        {
                            var trials = lifts.PausliftInputs(maximum, Stop);
                            foreach (var rows in trials)
                            {
                                if (Stop()) break;
                                Evaluate(worker, new Candidate { Inputs = rows, Resume = parent, FirstFrame = parent.Depth }, true, batch);
                            }
                            if (_options.TryWallclips && trials.Length != 0) sim.Restore(parent.State);
                        }
                        if (_options.TryWallclips && sim is IWallclipSearchSimulation techniques)
                            foreach (var rows in techniques.WallclipInputs(maximum))
                            {
                                if (Stop()) break;
                                Evaluate(worker, new Candidate { Inputs = rows, Resume = parent, FirstFrame = parent.Depth }, true, batch, wallclipTrial: true);
                                batch.WallclipTrials++;
                            }
                        maximum = Math.Min(maximum, Math.Max(_options.ChunkFrames, Math.Min(64, (int)Math.Ceiling(_job.Fps * .12))));
                        if (_route.DistanceToNext(parent.State) < Math.Max(_job.HalfWidth, _job.HalfHeight) * 3 + _route.Next(parent.State.Checkpoint).Radius)
                            maximum = Math.Min(maximum, Math.Max(2, (int)Math.Ceiling((double)_job.Fps / 50)));
                        foreach (var input in OrderedActions(parent))
                        {
                            if (Stop() || maximum <= 0) break;
                            if (fast != null) fast.RestoreBranch(branch); else sim.Restore(saved);
                            var positions = new List<MotionVector>(maximum); var nodes = new List<Node>();
                            for (int step = 1; step <= maximum && !Stop(); step++)
                            {
                                long before = sim.State.Pus; batch.Frames++;
                                if (!sim.Step(input, _options.Abilities, out string reason))
                                {
                                    Blocked(batch, reason);
                                    if (reason != null && _job.Routes != null)
                                        nodes.Add(new Node { Parent = parent, Input = input, Duration = positions.Count,
                                            Depth = parent.Depth + positions.Count, State = sim.State.Copy(), BlockedBy = reason, PreviewOnly = true });
                                    break;
                                }
                                batch.Pus += sim.State.Pus - before; positions.Add(sim.State.Player.Position);
                                bool goal = AtGoal(sim.State);
                                if (goal || HoldEndpoint(step, maximum, _options.ChunkFrames))
                                {
                                    var node=new Node { Parent = parent, Input = input, Duration = step, Depth = parent.Depth + step,
                                        State = sim.State.Copy(), Owner = worker.Index };
                                    if(goal)PriceGoal(sim,node,batch);nodes.Add(node);
                                }
                                if (goal) break;
                            }
                            var trace = positions.ToArray(); foreach (var node in nodes) { node.Positions = trace; batch.Nodes.Add(node); }
                            batch.Evaluated++;
                        }
                    }
                });
                foreach (var batch in output) {if(batch!=null)_result.WorkerTasks++;Consume(batch);}
            }
            private List<int>[] Partition(List<Node> nodes)
            {
                var groups = Enumerable.Range(0, _options.Workers).Select(_ => new List<int>()).ToArray();
                int target = (nodes.Count + _options.Workers - 1) / _options.Workers;
                for (int i = 0; i < nodes.Count; i++)
                {
                    int owner = nodes[i].Owner, least = 0;
                    for (int j = 1; j < groups.Length; j++) if (groups[j].Count < groups[least].Count) least = j;
                    if (owner < 0 || owner >= groups.Length || groups[owner].Count >= target) owner = least;
                    groups[owner].Add(i);
                }
                return groups;
            }
            private Batch Evaluate(BeamWorkers.Worker worker, Candidate candidate, bool retain, Batch batch = null, bool wallclipTrial = false,
                BoxApproach box = null, int boxFrames = 0)
            {
                batch ??= new Batch(); var sim = worker.Sim; var parent = candidate.Resume ?? _root;
                sim.Restore(parent.State);
                var rows = new List<FrameInput>(16); var positions = new List<MotionVector>(16);
                int end = Math.Min(candidate.FirstFrame + (box == null ? candidate.Inputs.Length : boxFrames), FrameWindow);
                for (int frame = parent.Depth; frame < end && !Stop(); frame++)
                {
                    var input = box == null ? candidate.Inputs[frame - candidate.FirstFrame] :
                        box.Input(sim.State, _route.Next(sim.State.Checkpoint).X);
                    long before = sim.State.Pus; batch.Frames++;
                    bool airborne = box != null && !sim.State.Player.Grounded;
                    bool wasRecentlyJumping = wallclipTrial && sim.State.Player.RecentlyJumped;
                    if (!sim.Step(input, _options.Abilities, out var reason))
                    {
                        Blocked(batch, reason);
                        if (reason != null && _job.Routes != null && !sim.State.MenuOpen)
                            batch.Nodes.Add(new Node { Parent = parent, Rows = rows.ToArray(), Positions = positions.ToArray(),
                                Duration = rows.Count, Depth = frame, State = sim.State.Copy(), BlockedBy = reason, PreviewOnly = true });
                        break;
                    }
                    _job.WallclipTime?.Reached(sim.State.Checkpoint);
                    batch.Pus += sim.State.Pus - before; rows.Add(input); positions.Add(sim.State.Player.Position);
                    bool goal = AtGoal(sim.State);
                    bool takeoff = wallclipTrial && !wasRecentlyJumping && sim.State.Player.RecentlyJumped && sim.State.Player.NormalJump;
                    if (!sim.State.MenuOpen && (goal || takeoff || (airborne && sim.State.Player.Grounded) || rows.Count >= 16 || frame + 1 == end))
                    {
                        parent = new Node { Parent = parent, Rows = rows.ToArray(), Positions = positions.ToArray(), Duration = rows.Count,
                            Depth = frame + 1, Owner = worker.Index, State = sim.State.Copy() };
                        if(goal)PriceGoal(sim,parent,batch);
                        batch.Nodes.Add(parent); rows.Clear(); positions.Clear();
                        if (retain) (sim as IBranchSearchSimulation)?.CaptureBranch();
                    }
                    if (goal) break;
                }
                batch.Evaluated++; return batch;
            }
            private bool Refine()
            {
                if (_best == null || Stop()) return false;
                var candidates = new List<Candidate>();
                for (int attempt = 0; attempt < 24 && candidates.Count < Math.Max(2, _options.Workers * 2); attempt++)
                {
                    var route = _plateaus[(_mutationSerial / 8) % _plateaus.Count];
                    int serial = _mutationSerial++;
                    int round = serial / 8;
                    // Give each refinement family a turn even on a short budget.
                    // A long sweep of single-frame cuts used to delay splices and
                    // alternative movement until hundreds of attempts had passed.
                    var candidate = (serial % 8) switch
                    {
                        0 => ShortenHold(route, round * 2, _job),
                        1 => Mutate(route, 33 + round % 32, _random, _job, _archive),
                        2 => Mutate(route, 225 + round, _random, _job, _archive),
                        3 => ShortenHold(route, round * 2 + 1, _job),
                        4 => Mutate(route, 65 + round % 32, _random, _job, _archive),
                        5 => Mutate(route, 226 + round * 6, _random, _job, _archive),
                        6 => Mutate(route, 97 + round % 128, _random, _job, _archive),
                        _ => Mutate(route, round % 33, _random, _job, _archive)
                    };
                    if (candidate == null || candidate.Inputs.Length == 0 || candidate.Inputs.Length > _options.FrameLimit || SameRows(candidate.Inputs, route.Inputs)) continue;
                    if (!ReferenceEquals(route, _best)) _result.PlateauDrifts++;
                    candidates.Add(candidate);
                }
                if (candidates.Count == 0) { _refinementStalls += 4; return false; }
                var before = _best;
                EvaluateRefinements(candidates);
                _refinementStalls = !ReferenceEquals(_best, before) ? 0 : _refinementStalls + candidates.Count; return true;
            }
            private void EvaluateRefinements(List<Candidate> candidates)
            {
                var groups = Partition(candidates.Select(c => c.Resume ?? _root).ToList()); var output = new Batch[candidates.Count];
                _result.StolenTasks += _workers.RunTasks(groups,_options.ExperimentalWorkStealing,(worker,index) => {
                    if (!Stop()) output[index] = Evaluate(worker, candidates[index], false);
                });
                for (int i = 0; i < output.Length; i++)
                {
                    if (output[i] == null) continue;
                    _result.Refinements++; if (candidates[i].Splice) _result.Splices++;
                    _result.WorkerTasks++;
                    Consume(output[i]);
                }
            }
            private void Explore()
            {
                // Random continuations can discover combinations that a
                // single repeated input cannot. Snapshots remain worker-owned;
                // Evaluate restores the selected state's immutable history.
                int limit = _job.Objective?.HasLookahead == true || _budget != null ? FrameWindow : _best?.Inputs.Length ?? FrameWindow;
                var candidates = new List<Candidate>();
                for (int attempt = 0; attempt < Math.Max(2, _options.Workers * 2) && !Stop(); attempt++)
                {
                    var parent = attempt % 4 == 0 ? _root : _archive.Sample(limit, _random) ?? _root;
                    if (parent.Depth >= limit) continue;
                    int end = Math.Min(limit, parent.Depth + Math.Max(32, Math.Min(512, _job.Fps * 2)));
                    var rows = new FrameInput[end];
                    // Prefix rows are already represented by parent; Evaluate
                    // reads only the generated suffix from parent.Depth onward.
                    for (int frame = parent.Depth; frame < end;)
                    {
                        var input = _actions[_random.Next(_actions.Length)];
                        if (frame == parent.Depth && attempt % 2 == 0)
                            input.X = Math.Sign(_route.Next(parent.State.Checkpoint).X - parent.State.Player.Position.X);
                        if (input.X != 0 && _random.Next(4) == 0) input.X *= .8f;
                        int hold = Math.Min(end - frame, 1 << _random.Next(0, 7));
                        for (int i = 0; i < hold; i++) rows[frame++] = input;
                    }
                    candidates.Add(new Candidate { Inputs = rows, Resume = parent });
                }
                var output = new Batch[candidates.Count];
                var groups = Partition(candidates.Select(c => c.Resume).ToList());
                _result.StolenTasks += _workers.RunTasks(groups, _options.ExperimentalWorkStealing, (worker, index) => {
                    if (!Stop()) output[index] = Evaluate(worker, candidates[index], false);
                });
                foreach (var batch in output) { if (batch != null) _result.WorkerTasks++; Consume(batch); }
                if (_gpu != null && !_options.GpuSearch && _round % 3 == 0 && !Stop())
                    ExploreGpu(candidates.Select(candidate => candidate.Resume).Distinct());
            }
            // Single in-flight batch. Each result owns its original parent
            // mapping. Submit the next batch before replaying the finalists.
            private void PumpGpu(IEnumerable<Node> parents)
            {
                if (_pendingGpu != null && !_pendingGpu.IsCompleted) return;
                var previous = _pendingGpu?.GetAwaiter().GetResult();
                _pendingGpu = null;
                if (!Stop()) ExploreGpu(parents);
                if (previous != null) ConsumeGpu(previous);
            }
            private void ExploreGpu(IEnumerable<Node> parents)
            {
                int limit = _job.Objective?.HasLookahead == true || _budget != null ? FrameWindow : _best?.Inputs.Length ?? FrameWindow;
                int horizon = _options.GpuSearch ? Math.Min(320, (int)Math.Ceiling(_job.Fps * (_options.TryWallclips ? 1.1 : .55)))
                    : Math.Min(96, (int)Math.Ceiling(_job.Fps * .35));
                var sources = parents.Where(parent => parent.Depth < limit && !AtGoal(parent.State)).Take(4).ToArray();
                if (sources.Length == 0) return;
                var anchors = sources.Select(parent => new BeamGpuAnchor(parent.State, _route.Next(parent.State.Checkpoint),
                    Math.Min(horizon, limit - parent.Depth))).ToArray();
                int seed = unchecked(_options.Seed + _round * 7919);
                GpuBatch Screen()
                {
                    var proposals = _gpu.Screen(_job, anchors, seed, out int rollouts);
                    return new GpuBatch { Sources = sources, Proposals = proposals, Rollouts = rollouts };
                }
                if (_options.GpuSearch) _pendingGpu = Task.Run(Screen);
                else ConsumeGpu(Screen());
            }
            private void ConsumeGpu(GpuBatch gpuBatch)
            {
                var sources = gpuBatch.Sources;
                var proposals = gpuBatch.Proposals;
                _result.GpuRollouts += gpuBatch.Rollouts;
                if (proposals.Count == 0 || Stop()) return;
                var groups = Partition(proposals.Select(proposal => sources[proposal.Anchor]).ToList());
                var output = new Batch[proposals.Count];
                _result.StolenTasks += _workers.RunTasks(groups, _options.ExperimentalWorkStealing, (worker, index) =>
                {
                    if (Stop()) return;
                    var proposal = proposals[index];
                    var parent = sources[proposal.Anchor];
                    output[index] = Evaluate(worker, new Candidate { Inputs = proposal.Inputs, Resume = parent, FirstFrame = parent.Depth },
                        true, wallclipTrial: proposal.WallclipTrial);
                    if (proposal.WallclipTrial) output[index].WallclipTrials++;
                });
                foreach (var batch in output)
                {
                    if (batch == null) continue;
                    _result.GpuProposals++;
                    _result.WorkerTasks++;
                    Consume(batch);
                }
            }
            private void PriceGoal(ISearchSimulation simulation,Node node,Batch batch)
            {
                var price=_job.Objective?.Evaluate(simulation,node.Depth,_options.Abilities)??new CheckpointSearchObjective.Evaluation(node.Depth,0);
                node.GoalScore=price.Score;node.GoalDistance=price.Distance;
                batch.LookaheadFrames+=price.Frames;batch.Frames+=price.Frames;batch.Pus+=price.Pus;batch.Unsupported+=price.Unsupported;
            }
            private FrameInput[] OrderedActions(Node parent)
            {
                var ordered=(FrameInput[])_actions.Clone(); var p=parent.State.Player;
                var target=_route.Next(parent.State.Checkpoint);
                double dx=target.X-p.Position.X,dy=target.Y-p.Position.Y;
                double distance=Math.Max(1,Math.Sqrt(dx*dx+dy*dy));
                double Priority(FrameInput input)
                {
                    double value=(dx*input.X+dy*input.Y)/distance;
                    if(input.Down(Buttons.Jump))value+=dy>_job.HalfHeight && p.Grounded ? .5 : -.1;
                    if(input.Down(Buttons.Dash))value+=distance>_job.HalfWidth*6 && p.AirDashes>0 ? .25 : -.15;
                    return value;
                }
                Array.Sort(ordered,(a,b) => {int c=Priority(b).CompareTo(Priority(a));if(c!=0)return c;
                    c=((int)a.Held).CompareTo((int)b.Held);if(c!=0)return c;c=a.X.CompareTo(b.X);return c!=0?c:a.Y.CompareTo(b.Y);});
                return ordered;
            }
        }
        private static void Blocked(Batch batch, string reason)
        { if (reason != null) { batch.Unsupported++; if (batch.Reasons.Count < 8 && !batch.Reasons.Contains(reason)) batch.Reasons.Add(reason); } }
        private static bool HoldEndpoint(int frame, int maximum, int hint) => frame == 1 || frame == maximum || frame == hint || (frame & (frame - 1)) == 0;
        private static IEnumerable<FrameInput> Actions(SearchAbilities abilities)
        {
            for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++)
                for (int jump = 0; jump <= ((abilities & SearchAbilities.Jump) != 0 ? 1 : 0); jump++)
                    for (int dash = 0; dash <= ((abilities & SearchAbilities.Dash) != 0 ? 1 : 0); dash++)
                        yield return new FrameInput { X = x, Y = y, Held = (jump == 1 ? Buttons.Jump : 0) | (dash == 1 ? Buttons.Dash : 0) };
        }
        private static double Distance(CheckpointRoute route, SearchState state)
        { return route.Remaining(state); }
        private static double Score(SearchState state, int depth,CheckpointRoute route,GeometryGuide guide, bool maintainMomentum)
        {
            var p = state.Player;var next=route.Next(state.Checkpoint);double dx=next.X-p.Position.X,dy=next.Y-p.Position.Y;
            double distance = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            double detour = guide?.ExtraDistance(p.Position, state.Checkpoint, distance) ?? 0;
            double carry = maintainMomentum ? MomentumPolicy.Credit(p.Position, p.Velocity, p.Momentum, next, state.HorizontalTarget) : 0;
            return route.Remaining(state) + detour - carry - Math.Min(distance * .25, (dx * p.Velocity.X + dy * p.Velocity.Y) / distance * .04) + depth * .015;
        }
        private static FrameInput[] FilterSeed(FrameInput[] inputs, SearchOptions options)
        {
            var abilities = options.Abilities;
            Buttons mask = ((abilities & SearchAbilities.Jump) != 0 ? Buttons.Jump : 0) | ((abilities & SearchAbilities.Dash) != 0 ? Buttons.Dash : 0);
            if (options.TryPauslifts) mask |= Buttons.Menu;
            for (int i = 0; i < inputs.Length; i++) { var row = inputs[i]; row.Held &= mask; row.Press &= mask; row.Release &= mask; inputs[i] = row; }
            return inputs;
        }
        private static Route BuildRoute(Node end)
        {
            var nodes = new List<Node>(); for (var n = end; n != null; n = n.Parent) nodes.Add(n); nodes.Reverse();
            var inputs = new FrameInput[end.Depth]; var path = new MotionVector[end.Depth + 1]; path[0] = nodes[0].State.Player.Position;
            foreach (var n in nodes) for (int i = 0; i < n.Duration; i++)
            { int frame = n.Depth - n.Duration + i; inputs[frame] = n.Rows == null ? n.Input : n.Rows[i]; path[frame + 1] = n.Positions[i]; }
            return new Route { End = end, Inputs = inputs, Path = path, Nodes = nodes.ToArray() };
        }
        private static bool SameRow(FrameInput a, FrameInput b) => a.X == b.X && a.Y == b.Y && a.Held == b.Held && a.ExactEdges == b.ExactEdges && a.Press == b.Press && a.Release == b.Release;
        internal static bool SameRows(FrameInput[] a, FrameInput[] b)
        { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (!SameRow(a[i], b[i])) return false; return true; }
    }
}
