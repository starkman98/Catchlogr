using Catchlogr.Application.Validators;
using FluentAssertions;

namespace Catchlogr.Tests.Validators;

/// <summary>Keep mobile and API actual-end validation aligned at the boundary.</summary>
public sealed class TripChronologyTests
{
    /// <summary>Only the actual end limits catches and follows the clock skew policy.</summary>
    [Fact]
    public void PlanCanBeFutureOrPastButMustFollowStart()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var start = now.AddHours(-2);
        TripChronology.TimeError(new(start, null), true, start.AddTicks(9), now).Should().NotBeNull();
        TripChronology.TimeError(new(start, null), true, start.AddHours(1), now).Should().BeNull();
        TripChronology.TimeError(new(start, null), true, now.AddDays(1), now).Should().BeNull();
        TripChronology.TimeError(new(start, now), false, now.AddDays(1), now).Should().BeNull();
    }

    /// <summary>Two minutes of clock drift is allowed. A later end is a plan.</summary>
    [Fact]
    public void ActualEnd_ClockSkewHasAnInclusiveLimit()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var limit = now.AddMinutes(2);
        TripChronology.EndError(now, limit, false, now).Should().BeNull();
        TripChronology.EndError(now, limit.AddTicks(1), false, now).Should().NotBeNull();
        TripChronology.EndError(now, now.AddTicks(1), false, now).Should().NotBeNull();
        TripChronology.EndError(now, now.AddMicroseconds(1), false, now).Should().BeNull();
    }
}
