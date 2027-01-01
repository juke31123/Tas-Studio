using System;

namespace Igtap.Tas.Core.Search
{
    public sealed class SearchCheckpoint
    {
        public float X,Y,Radius=24;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public LevelGate Gate;
        public SearchCheckpoint Copy() => new SearchCheckpoint { X=X, Y=Y, Radius=Radius, Gate=Gate?.Copy() };
        public void Validate()
        {
            if(!Movie.Finite(X)||!Movie.Finite(Y)||!Movie.Finite(Radius)||Radius<1||Radius>1000)
                throw new ArgumentException("Checkpoint coordinates must be finite; radius must be 1-1000.");
            Gate?.Validate();
        }
    }
    // Progress belongs to a trajectory, not to a map cell or global search.
    public sealed class CheckpointRoute
    {
        private readonly SearchCheckpoint[] _points;
        private readonly ForbiddenZone[] _zones;
        private readonly double[] _remaining;
        public int Count=>_points.Length;
        public bool HasForbiddenZones => _zones.Length != 0;
        public SearchCheckpoint this[int index]=>_points[index];
        public CheckpointRoute(SearchOptions options)
        {
            _points=options.Checkpoints.Length==0?new[]{new SearchCheckpoint{X=options.GoalX,Y=options.GoalY,Radius=options.GoalRadius}}:
                Array.ConvertAll(options.Checkpoints,p=>p.Copy());
            _zones = options.ForbiddenZones;
            _remaining=new double[Count];
            for(int i=Count-2;i>=0;i--)_remaining[i]=_remaining[i+1]+Math.Max(0,Distance(_points[i].X,_points[i].Y,_points[i+1])-_points[i+1].Radius);
        }
        // Bounds steer the search. Only the course script can award a gate.
        internal static double Distance(float x,float y,SearchCheckpoint point)
        {
            double dx=x-point.X,dy=y-point.Y;
            if (point.Gate == null) return Math.Sqrt(dx*dx+dy*dy);
            dx = Math.Max(0, Math.Abs(dx)-point.Gate.HalfWidth);
            dy = Math.Max(0, Math.Abs(dy)-point.Gate.HalfHeight);
            return Math.Sqrt(dx*dx+dy*dy) + point.Radius;
        }
        public int AdvanceState(int progress, SearchState state) => Advance(progress, state.Player.Position, state.Course, state.MenuOpen);
        public int Advance(int progress,MotionVector position, CourseSignal course = CourseSignal.Inactive, bool menuOpen = false)
        {
            if(progress<0||progress>Count)throw new ArgumentOutOfRangeException(nameof(progress));
            if (progress > 0 && _points[0].Gate != null && course == CourseSignal.Inactive) return 0;
            while (progress < Count)
            {
                if (menuOpen && progress == Count - 1) break;
                var p = _points[progress];
                bool hit = p.Gate == null ? Distance(position.X, position.Y, p) <= p.Radius :
                    p.Gate.Finish ? course == CourseSignal.Finished : course != CourseSignal.Inactive;
                if (!hit) break;
                progress++;
            }
            return progress;
        }
        // Geometric approximation for path-only mutation hints, never used for scoring a finish.
        internal int Estimate(int progress, MotionVector at)
        {
            while (progress < Count && Distance(at.X, at.Y, _points[progress]) <= _points[progress].Radius) progress++;
            return progress;
        }
        public SearchCheckpoint Next(int progress)=>_points[Math.Min(progress,Count-1)];
        public string BlockedBy(MotionVector from, MotionVector to) => ForbiddenZone.BlockedBy(_zones, from, to);
        public double DistanceToNext(SearchState state)=>state.Checkpoint==Count?0:Distance(state.Player.Position.X,state.Player.Position.Y,Next(state.Checkpoint));
        public double DistanceToNext(int progress, MotionVector position) => progress >= Count ? 0 :
            Math.Max(0, Distance(position.X, position.Y, Next(progress)) - Next(progress).Radius);
        public bool Finished(SearchState state)=>!state.MenuOpen && state.Checkpoint==Count && (_points[Count-1].Gate != null
            ? AdvanceState(Count-1, state) == Count : Distance(state.Player.Position.X,state.Player.Position.Y,_points[Count-1])<=_points[Count-1].Radius);
        public double Remaining(SearchState state)=>state.Checkpoint==Count?0:Math.Max(0,DistanceToNext(state)-Next(state.Checkpoint).Radius)+_remaining[state.Checkpoint];
        public int[] Progress(MotionVector[] path){var result=new int[path.Length];int progress=0;for(int i=0;i<path.Length;i++)result[i]=progress=Estimate(progress,path[i]);return result;}
    }
    internal sealed class RouteSearchSimulation : IBranchSearchSimulation, IWallclipSearchSimulation
    {
        private readonly ISearchSimulation _inner;
        private readonly CheckpointRoute _route;
        private int _progress;
        private sealed class Branch {internal RouteSearchSimulation Owner;internal object Token;internal SearchState State;internal int Progress;}
        internal RouteSearchSimulation(ISearchSimulation inner,CheckpointRoute route)
        {_inner=inner;_route=route;_progress=route.AdvanceState(0,inner.State);inner.State.Checkpoint=_progress;}
        public SearchState State=>_inner.State;
        internal IBoxSearchSimulation Boxes => _inner as IBoxSearchSimulation;
        internal IPausliftSearchSimulation Pauslifts => _inner as IPausliftSearchSimulation;
        internal IMomentumSearchSimulation Momentum => _inner as IMomentumSearchSimulation;
        public SearchCacheStatistics CacheStatistics=>(_inner as IBranchSearchSimulation)?.CacheStatistics??default;
        public FrameInput[][] WallclipInputs(int framesRemaining) =>
            (_inner as IWallclipSearchSimulation)?.WallclipInputs(framesRemaining) ?? Array.Empty<FrameInput[]>();
        public void Restore(SearchState state){int progress=state.Checkpoint;_inner.Restore(state);_progress=progress;State.Checkpoint=progress;}
        public bool Step(FrameInput input,SearchAbilities abilities,out string reason)
        {
            var previous = State.Player.Position;
            bool alive = _inner.Step(input, abilities, out reason);
            if (alive)
            {
                reason = _route.BlockedBy(previous, State.Player.Position);
                alive = reason == null;
                if (alive) _progress = _route.AdvanceState(_progress, State);
            }
            State.Checkpoint = _progress;
            return alive;
        }
        public object CaptureBranch()=>new Branch{Owner=this,Token=(_inner as IBranchSearchSimulation)?.CaptureBranch(),State=_inner is IBranchSearchSimulation?null:State.Copy(),Progress=_progress};
        public void RestoreBranch(object token)
        {
            if(!(token is Branch branch)||!ReferenceEquals(branch.Owner,this))throw new InvalidOperationException("A route snapshot belongs to another worker.");
            if(_inner is IBranchSearchSimulation cached)cached.RestoreBranch(branch.Token);else _inner.Restore(branch.State);
            _progress=branch.Progress;State.Checkpoint=_progress;
        }
    }
}
