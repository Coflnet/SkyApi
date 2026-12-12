using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Jint;
using Jint.Runtime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Outcome of one execute call.</summary>
/// <param name="Output">JSON of what the script returned, possibly cut off</param>
/// <param name="Error">Error message if the script failed, null otherwise</param>
/// <param name="Logs">Lines written with console.log</param>
/// <param name="Functions">Functions the script called, in order</param>
/// <param name="Duration">How long the script ran</param>
public record McpExecuteResult(string Output, string Error, IReadOnlyList<string> Logs, IReadOnlyList<string> Functions, TimeSpan Duration);

/// <summary>
/// Runs agent scripts in Jint. Scripts only see the functions the client is allowed to use, results reach the script
/// as parsed JSON, never as .NET objects, so a script can not walk .NET members.
/// </summary>
public class McpSandbox
{
    /// <summary>Most characters of the returned JSON, longer output is cut off.</summary>
    public const int MaxOutputLength = 16_000;
    /// <summary>Most console.log lines kept.</summary>
    public const int MaxLogLines = 50;
    /// <summary>Wall clock limit of one script including the functions it calls.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    private readonly McpCatalog catalog;
    private readonly JsonSerializerSettings jsonSettings;
    private readonly ILogger<McpSandbox> logger;

    /// <summary>Creates a new instance.</summary>
    public McpSandbox(McpCatalog catalog, IOptions<MvcNewtonsoftJsonOptions> mvcJson, ILogger<McpSandbox> logger)
    {
        this.catalog = catalog;
        // same shape as the http api returns
        jsonSettings = mvcJson.Value.SerializerSettings;
        this.logger = logger;
    }

    /// <summary>Runs the script on a worker thread, function calls block that thread, not the request.</summary>
    public Task<McpExecuteResult> Run(McpCall call, string code)
        => Task.Factory.StartNew(() => RunBlocking(call, code), call.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private McpExecuteResult RunBlocking(McpCall call, string code)
    {
        var stopwatch = Stopwatch.StartNew();
        var logs = new List<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(call.CancellationToken);
        timeout.CancelAfter(Timeout);
        var engine = new Engine(options => options
            .Strict()
            .TimeoutInterval(Timeout)
            .MaxStatements(200_000)
            .LimitMemory(64_000_000)
            .LimitRecursion(64)
            .CancellationToken(timeout.Token));

        engine.SetValue("__call", new Func<string, string, string>((name, argsJson) => CallFunction(call, name, argsJson)));
        engine.SetValue("__log", new Action<string>(line =>
        {
            if (logs.Count < MaxLogLines)
                logs.Add(line?.Length > 500 ? line[..500] + "…" : line);
        }));

        try
        {
            engine.Execute(Bootstrap(call.Principal));
            // line 1 of the wrapper is the function head, so errors point one line below the agent's line
            var wrapped = "(async () => {\n" + code + "\n})().then(v => JSON.stringify(v === undefined ? null : v))";
            var output = engine.Evaluate(wrapped).UnwrapIfPromise().AsString();
            return new McpExecuteResult(Cap(output), null, logs, call.CalledFunctions, stopwatch.Elapsed);
        }
        catch (JavaScriptException e)
        {
            return Failed(WithLine(e.Message, e.Location.Start.Line));
        }
        catch (PromiseRejectedException e)
        {
            // errors thrown inside the async wrapper reject its promise
            return Failed(DescribeRejection(e.RejectedValue));
        }
        catch (Exception e) when (e is TimeoutException or ExecutionCanceledException or OperationCanceledException)
        {
            return Failed($"The script was stopped after {Timeout.TotalSeconds:0} seconds, make fewer calls or return earlier");
        }
        catch (Exception e) when (e is StatementsCountOverflowException or MemoryLimitExceededException or RecursionDepthOverflowException)
        {
            return Failed($"The script was stopped: {e.Message}");
        }
        catch (Exception e) when (e.GetType().Name.Contains("Parse") || e.GetType().Name.Contains("Syntax"))
        {
            return Failed($"Syntax error: {e.Message}");
        }

        McpExecuteResult Failed(string error) => new(null, error, logs, call.CalledFunctions, stopwatch.Elapsed);
    }

    /// <summary>Defines one frozen object per namespace with the functions this client may call.</summary>
    internal string Bootstrap(McpPrincipal principal)
    {
        var builder = new StringBuilder();
        builder.AppendLine("""
            const __fn = (name) => (...args) => {
              const r = JSON.parse(__call(name, JSON.stringify(args)));
              if (r.error) { const e = new Error(r.error.message); e.code = r.error.code; throw e; }
              return r.value;
            };
            const console = Object.freeze({ log: (...a) => __log(a.map(x => typeof x === 'string' ? x : JSON.stringify(x)).join(' ')) });
            """);
        foreach (var group in catalog.All.Where(f => principal.Allows(f.Group)).GroupBy(f => f.Name.Split('.')[0]))
        {
            var members = group.Select(f => $"{JsonConvert.SerializeObject(f.Name.Split('.')[1])}: __fn({JsonConvert.SerializeObject(f.Name)})");
            builder.AppendLine($"const {group.Key} = Object.freeze({{ {string.Join(", ", members)} }});");
        }
        return builder.ToString();
    }

    /// <summary>Runs one function call of a script and answers with {"value": ...} or {"error": {code, message}}.</summary>
    internal string CallFunction(McpCall call, string name, string argsJson)
    {
        var function = catalog.Get(name);
        if (function == null)
            return Error("unknown_function", $"{name} does not exist, use the search tool to find functions");
        if (!call.Principal.Allows(function.Group))
            return Error("permission_missing", $"{name} needs the {function.Group} permission, the user can turn it on in the MCP settings on sky.coflnet.com");
        if (call.CalledFunctions.Count >= McpCall.MaxCalls)
            return Error("too_many_calls", $"A script may make at most {McpCall.MaxCalls} function calls");
        call.CalledFunctions.Add(name);
        try
        {
            var args = string.IsNullOrEmpty(argsJson) ? new JArray() : JArray.Parse(argsJson);
            var result = Unwrap(function.Run(call, new McpArgs(name, args)).GetAwaiter().GetResult());
            return JsonConvert.SerializeObject(new { value = result }, jsonSettings);
        }
        catch (CoflnetException e)
        {
            return Error(e.Slug, e.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException e)
        {
            return Error("invalid_argument", $"{name}: {e.Message}");
        }
        catch (Exception e)
        {
            logger.LogError(e, "MCP function {Function} failed for user {UserId}", name, call.Principal.User.Id);
            return Error("internal_error", $"{name} failed, try again later or with other arguments");
        }
    }

    /// <summary>Controllers may return ActionResult, only the value is passed on.</summary>
    internal static object Unwrap(object result)
    {
        if (result is IConvertToActionResult convertible && result.GetType().IsGenericType)
        {
            var value = result.GetType().GetProperty("Value")?.GetValue(result);
            if (value != null)
                return value;
            result = convertible.Convert();
        }
        return result switch
        {
            ObjectResult objectResult when objectResult.StatusCode is null or < 400 => objectResult.Value,
            ObjectResult objectResult => throw ErrorFrom(objectResult.StatusCode.Value, objectResult.Value),
            StatusCodeResult status when status.StatusCode >= 400 => throw ErrorFrom(status.StatusCode, null),
            StatusCodeResult => null,
            _ => result
        };
    }

    /// <summary>Turns an error response of a controller into the error a script sees, keeping its slug and message.</summary>
    private static CoflnetException ErrorFrom(int status, object value)
    {
        var fallback = status switch
        {
            401 => "unauthorized",
            403 => "forbidden",
            404 => "not_found",
            429 => "rate_limited",
            503 => "unavailable",
            _ => "request_failed"
        };
        if (value is string text)
            return new CoflnetException(fallback, text);
        JObject body = null;
        try
        {
            body = value == null ? null : JObject.FromObject(value);
        }
        catch (Exception)
        {
            // not an object, use the status
        }
        var slug = body?.GetValue("slug", StringComparison.OrdinalIgnoreCase)?.ToString()
            ?? body?.GetValue("error", StringComparison.OrdinalIgnoreCase)?.ToString();
        var message = body?.GetValue("message", StringComparison.OrdinalIgnoreCase)?.ToString();
        return new CoflnetException(string.IsNullOrEmpty(slug) ? fallback : slug, message ?? slug ?? $"status {status}");
    }

    private static string DescribeRejection(Jint.Native.JsValue value)
    {
        if (value is not Jint.Native.Object.ObjectInstance error)
            return value.ToString();
        var message = error.Get("message");
        var code = error.Get("code");
        var text = message.IsUndefined() ? value.ToString() : message.ToString();
        if (code.IsString())
            text = $"{code}: {text}";
        // the stack looks like "Error: broken\n   at <anonymous>:3:7"
        var stack = error.Get("stack");
        var match = stack.IsString() ? System.Text.RegularExpressions.Regex.Match(stack.ToString(), @":(\d+):\d+") : null;
        return match?.Success == true ? WithLine(text, int.Parse(match.Groups[1].Value)) : text;
    }

    /// <summary>Line 1 of the wrapper is the function head, so the agent's line is one less.</summary>
    private static string WithLine(string message, int wrapperLine)
        => wrapperLine > 1 ? $"{message} (line {wrapperLine - 1})" : message;

    private static string Error(string code, string message)
        => JsonConvert.SerializeObject(new { error = new { code, message } });

    private static string Cap(string output)
    {
        if (output == null || output.Length <= MaxOutputLength)
            return output;
        return output[..MaxOutputLength] + $"\n[cut off after {MaxOutputLength} of {output.Length} characters, return only the fields and rows you need]";
    }
}
