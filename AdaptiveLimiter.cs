using System;
using System.Threading;
using System.Threading.Tasks;

namespace AdaptiveCoverCapture
{
    internal sealed class AdaptiveLimiter
    {
        private readonly SpeedMode _mode;
        private int _currentConcurrency = 1;
        private int _successStreak;
        private int _dynamicDelayMs;
        private DateTime _cooldownUntilUtc = DateTime.MinValue;

        public AdaptiveLimiter(SpeedMode mode)
        {
            _mode = mode;
        }

        public int CurrentConcurrency => _currentConcurrency;

        public async Task WaitIfNeeded(CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            if (_cooldownUntilUtc > now)
            {
                await Task.Delay(_cooldownUntilUtc - now, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_dynamicDelayMs > 0)
            {
                await Task.Delay(_dynamicDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        public void ReportSuccess()
        {
            _successStreak += 1;
            if (_dynamicDelayMs > 0) _dynamicDelayMs = Math.Max(0, _dynamicDelayMs - 500);

            if (_successStreak >= 12 && _currentConcurrency < MaxConcurrency)
            {
                _currentConcurrency += 1;
                _successStreak = 0;
            }
        }

        public void ReportFailure(CaptureFailureKind kind)
        {
            _successStreak = 0;
            _currentConcurrency = Math.Max(1, _currentConcurrency - 1);

            switch (kind)
            {
                case CaptureFailureKind.Blocked:
                    _dynamicDelayMs = Math.Min(60000, Math.Max(_dynamicDelayMs * 2, 15000));
                    _cooldownUntilUtc = DateTime.UtcNow.AddSeconds(60);
                    break;
                case CaptureFailureKind.Timeout:
                    _dynamicDelayMs = Math.Min(30000, Math.Max(_dynamicDelayMs * 2, 8000));
                    break;
                default:
                    _dynamicDelayMs = Math.Min(15000, Math.Max(_dynamicDelayMs + 1000, 2000));
                    break;
            }
        }

        private int MaxConcurrency
        {
            get
            {
                switch (_mode)
                {
                    case SpeedMode.保守:
                        return 1;
                    case SpeedMode.快速:
                        return 4;
                    default:
                        return 2;
                }
            }
        }
    }

    internal enum CaptureFailureKind
    {
        Normal,
        Timeout,
        Blocked
    }
}
