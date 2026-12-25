using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Tracks instance-wide daily YouTube Data API <c>search.list</c> quota usage
/// (100 units per call) and an emergency upstream quota-exhaustion latch.
/// State is kept in memory and resets at midnight Pacific Time (America/Los_Angeles),
/// matching Google's YouTube Data API quota reset schedule, or on process restart
/// (restart the app if the Google Cloud quota is increased mid-day).
/// </summary>
public sealed class YoutubeQuotaBudget
{
    public const int SearchListUnitCost = 100;

    private static readonly TimeZoneInfo PacificTimeZone = ResolvePacificTimeZone();

    private readonly TimeProvider _timeProvider;
    private readonly int _dailyBudgetUnits;
    private readonly Lock _sync = new();
    private DateOnly _currentPacificDate;
    private DateOnly? _exhaustedOnPacificDate;
    private int _unitsUsedToday;

    public YoutubeQuotaBudget(
        IOptions<YoutubeApiOptions> apiOptions,
        TimeProvider timeProvider)
        : this(
            (apiOptions ?? throw new ArgumentNullException(nameof(apiOptions))).Value.DailySearchQuotaUnits,
            timeProvider)
    {
    }

    public YoutubeQuotaBudget(int dailyBudgetUnits, TimeProvider timeProvider)
    {
        _dailyBudgetUnits = Math.Max(0, dailyBudgetUnits);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _currentPacificDate = GetCurrentPacificDate();
    }

    internal int UnitsUsedToday
    {
        get
        {
            lock (_sync)
            {
                ResetIfNewDayLocked();
                return _unitsUsedToday;
            }
        }
    }

    internal int RemainingUnits
    {
        get
        {
            if (_dailyBudgetUnits <= 0)
            {
                return int.MaxValue;
            }

            lock (_sync)
            {
                ResetIfNewDayLocked();
                return Math.Max(0, _dailyBudgetUnits - _unitsUsedToday);
            }
        }
    }

    /// <summary>
    /// Throws <see cref="UserFacingException"/> when Google has already returned a
    /// daily quota exhaustion error for the current Pacific Time day, even if the
    /// local search budget guard is disabled.
    /// </summary>
    public void ThrowIfExhausted()
    {
        lock (_sync)
        {
            ResetIfNewDayLocked();
            if (_exhaustedOnPacificDate == _currentPacificDate)
            {
                throw CreateUpstreamExhaustedException();
            }
        }
    }

    /// <summary>
    /// Latches the upstream quota exhaustion flag for the remainder of the current
    /// Pacific Time day. Returns <see langword="true"/> only on the first call for the day.
    /// </summary>
    public bool MarkExhaustedUntilReset()
    {
        lock (_sync)
        {
            ResetIfNewDayLocked();
            if (_exhaustedOnPacificDate == _currentPacificDate)
            {
                return false;
            }

            _exhaustedOnPacificDate = _currentPacificDate;
            return true;
        }
    }

    public static UserFacingException CreateUpstreamExhaustedException(Exception? inner = null)
    {
        const string message =
            "YouTube's daily quota for this server has been used up. Please try again tomorrow or upload an audio file directly.";
        return inner is null
            ? new UserFacingException(message)
            : new UserFacingException(message, inner);
    }

    /// <summary>
    /// Reserves <paramref name="units"/> against the daily search budget or throws
    /// <see cref="UserFacingException"/> when the upstream quota or local daily budget is exhausted.
    /// </summary>
    public void EnsureSearchBudgetAndConsume(int units = SearchListUnitCost)
    {
        lock (_sync)
        {
            ResetIfNewDayLocked();

            if (_exhaustedOnPacificDate == _currentPacificDate)
            {
                throw CreateUpstreamExhaustedException();
            }

            if (units <= 0 || _dailyBudgetUnits <= 0)
            {
                return;
            }

            if (_unitsUsedToday + units > _dailyBudgetUnits)
            {
                throw new UserFacingException(
                    "The server's daily YouTube search quota has been reached. Please try again tomorrow or upload an audio file directly.");
            }

            _unitsUsedToday += units;
        }
    }

    private void ResetIfNewDayLocked()
    {
        var today = GetCurrentPacificDate();
        if (today != _currentPacificDate)
        {
            _currentPacificDate = today;
            _unitsUsedToday = 0;
            _exhaustedOnPacificDate = null;
        }
    }

    private DateOnly GetCurrentPacificDate()
    {
        var utcNow = _timeProvider.GetUtcNow();
        var pacificNow = TimeZoneInfo.ConvertTime(utcNow, PacificTimeZone);
        return DateOnly.FromDateTime(pacificNow.DateTime);
    }

    private static TimeZoneInfo ResolvePacificTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        }
        catch (TimeZoneNotFoundException)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.Utc;
            }
        }
    }
}
