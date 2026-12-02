using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
#nullable enable
namespace Coflnet.Sky.Core;

/// <summary>Provides tracing extension methods.</summary>
public static class TraceExtensions
{
    /// <summary>Longest text of one logged event.</summary>
    public const int MaxEventLength = 38_000;
    /// <summary>Most events <see cref="Log(Activity?, string)"/> adds to one activity. Callers can force sampling, so this is bounded.</summary>
    public const int MaxEventsPerActivity = 256;
    /// <summary>Most event characters <see cref="Log(Activity?, string)"/> adds to one activity in total.</summary>
    public const int MaxCharsPerActivity = 2_000_000;

    private sealed class EventState
    {
        public int Events;
        public long Chars;
        public bool Closed;
    }

    private static readonly ConditionalWeakTable<Activity, EventState> states = new();

    /// <summary>
    /// Log a string to the activity
    /// </summary>
    /// <param name="activity"></param>
    /// <param name="message"></param>
    /// <returns></returns>
    public static Activity? Log(this Activity? activity, string message)
    {
        if (activity is not { IsAllDataRequested: true })
            return activity;
        var text = Reserve(activity, message.Truncate(MaxEventLength));
        if (text == null)
            return activity;
        return AddEvent(activity, text);
    }

    /// <summary>
    /// Log a lazily built string to the activity, only building it when the activity is recorded and still has room
    /// </summary>
    /// <param name="activity"></param>
    /// <param name="message">Factory that is only invoked when the activity records data and is below its limits</param>
    /// <returns></returns>
    public static Activity? Log(this Activity? activity, Func<string> message)
    {
        if (activity is not { IsAllDataRequested: true })
            return activity;
        if (!HasRoom(activity))
            return activity.Log("");
        return activity.Log(message());
    }

    private static Activity AddEvent(Activity activity, string text)
    {
        return activity.AddEvent(new ActivityEvent("log", System.DateTimeOffset.Now, new ActivityTagsCollection(new[] { new KeyValuePair<string, object?>("message", text) })));
    }

    private static bool HasRoom(Activity activity)
    {
        var state = states.GetValue(activity, _ => new());
        lock (state)
            return !state.Closed && state.Events < MaxEventsPerActivity && state.Chars < MaxCharsPerActivity;
    }

    /// <summary>The text to add, a marker the first time a limit is passed, null once the marker was added.</summary>
    private static string? Reserve(Activity activity, string message)
    {
        var state = states.GetValue(activity, _ => new());
        lock (state)
        {
            if (state.Closed)
                return null;
            if (state.Events >= MaxEventsPerActivity || state.Chars >= MaxCharsPerActivity)
            {
                state.Closed = true;
                return $"events limited to {MaxEventsPerActivity} and {MaxCharsPerActivity} characters per activity, further ones are dropped";
            }
            var left = MaxCharsPerActivity - state.Chars;
            if (message.Length > left)
                message = message.Substring(0, (int)left);
            state.Events++;
            state.Chars += message.Length;
            return message;
        }
    }
}
#nullable restore
