using System;
using System.Threading;

namespace Igtap.Tas.Core.Search
{
    internal sealed class WallclipTimeBudget
    {
        internal const int ExtensionSeconds = 5;

        private readonly Func<double> _elapsed;
        private readonly double _deadline;
        private readonly int _checkpointCount;
        private readonly object _gate = new object();
        private int _reached, _opportunity = -1, _addedSeconds;
        private bool _expired;

        internal WallclipTimeBudget(Func<double> elapsed, double deadline, int checkpointCount)
        {
            _elapsed = elapsed;
            _deadline = deadline;
            _checkpointCount = checkpointCount;
        }

        internal int AddedSeconds => Volatile.Read(ref _addedSeconds);

        internal void Reached(int checkpoints)
        {
            if (checkpoints <= Volatile.Read(ref _reached)) return;
            lock (_gate) Volatile.Write(ref _reached, Math.Max(_reached, checkpoints));
        }

        internal void Consider(int checkpoint)
        {
            if (checkpoint < Volatile.Read(ref _reached) || checkpoint == Volatile.Read(ref _opportunity) || AddedSeconds != 0) return;
            lock (_gate)
                if (!_expired && checkpoint >= _reached && checkpoint < _checkpointCount)
                    Volatile.Write(ref _opportunity, Math.Max(_opportunity, checkpoint));
        }

        internal bool Expired()
        {
            double elapsed = _elapsed();
            int extra = AddedSeconds;
            if (elapsed < _deadline + extra) return false;
            if (extra != 0 || Volatile.Read(ref _expired)) return true;
            lock (_gate)
            {
                if (!_expired && _addedSeconds == 0 && _reached < _checkpointCount && _opportunity == _reached &&
                    elapsed < _deadline + ExtensionSeconds)
                    Volatile.Write(ref _addedSeconds, ExtensionSeconds);
                if (elapsed >= _deadline + _addedSeconds) Volatile.Write(ref _expired, true);
                return _expired;
            }
        }
    }
}
