using System;
using System.Diagnostics;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Core;
using NUnit.Framework;

namespace SkyApi.Helper;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class TraceExtensionLimitTests
{
    private ActivitySource source;
    private ActivityListener listener;

    [SetUp]
    public void Setup()
    {
        source = new ActivitySource("TraceExtensionsTests");
        listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "TraceExtensionsTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
    }

    [TearDown]
    public void TearDown()
    {
        listener.Dispose();
        source.Dispose();
    }

    [Test]
    public void EventsPerActivityAreLimitedAndTheFactoryIsNotCalledAfterwards()
    {
        using var activity = source.StartActivity("test");
        var calls = 0;

        for (var i = 0; i < 1000; i++)
            activity.Log(() => { calls++; return "line " + i; });

        calls.Should().Be(TraceExtensions.MaxEventsPerActivity);
        activity.Events.Count().Should().Be(TraceExtensions.MaxEventsPerActivity + 1);
        activity.Events.Count(e => ((string)e.Tags.First().Value).Contains("limited")).Should().Be(1);
    }

    [Test]
    public void TotalCharactersPerActivityAreLimited()
    {
        using var activity = source.StartActivity("test");
        var calls = 0;

        for (var i = 0; i < 200; i++)
            activity.Log(() => { calls++; return new string('x', 38_000); });

        var chars = activity.Events.Sum(e => ((string)e.Tags.First().Value).Length);
        chars.Should().BeLessThan(TraceExtensions.MaxCharsPerActivity + 1_000);
        calls.Should().BeLessThan(60);
        activity.Events.Count(e => ((string)e.Tags.First().Value).Contains("limited")).Should().Be(1);
    }

    [Test]
    public void NormalInventoriesAreNotAffected()
    {
        using var activity = source.StartActivity("test");

        for (var i = 0; i < 90; i++)
            activity.Log(() => "slot " + i + new string('d', 500));

        activity.Events.Should().HaveCount(90);
        activity.Events.Should().NotContain(e => ((string)e.Tags.First().Value).Contains("limited"));
    }

    [Test]
    public void ActivityWithoutRecordingNeverCallsTheFactory()
    {
        var calls = 0;

        ((Activity)null).Log(() => { calls++; return "x"; });

        calls.Should().Be(0);
    }

    [Test]
    public void LimitsApplyPerActivity()
    {
        using var first = source.StartActivity("first");
        for (var i = 0; i < 300; i++)
            first.Log("x");
        using var second = source.StartActivity("second");

        second.Log("y");

        second.Events.Should().HaveCount(1);
    }
}
