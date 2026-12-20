using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SSMPTestHarness.Core;

/// <summary>
/// Error with a machine-readable code that is returned to the harness as a structured error.
/// </summary>
internal sealed class HarnessException : Exception {
    public string Code { get; }
    public JToken? Details { get; }

    public HarnessException(string code, string message, JToken? details = null) : base(message) {
        Code = code;
        Details = details;
    }
}

/// <summary>A single command received from the harness daemon.</summary>
internal sealed class CommandRequest {
    public string Id { get; }
    public string Command { get; }
    public JObject Args { get; }
    public float TimeoutSeconds { get; }
    public float StartedRealtime { get; }

    /// <summary>Set by the handler when it completes successfully.</summary>
    public JToken? Result { get; set; }

    /// <summary>True once the dispatcher gave up on the command (timeout). Long handlers should check this.</summary>
    public bool Cancelled { get; internal set; }

    public CommandRequest(string id, string command, JObject args, float timeoutSeconds) {
        Id = id;
        Command = command;
        Args = args;
        // glob=PATTERN is `match` read as a glob (see MatchPattern).
        if (args.Count > 0 && args["glob"] is JValue { Type: JTokenType.String } g && args["match"] == null) args["match"] = Shared.MatchPattern.GlobToRegex((string) g!);
        TimeoutSeconds = timeoutSeconds;
        StartedRealtime = Time.realtimeSinceStartup;
    }

    public float ElapsedSeconds => Time.realtimeSinceStartup - StartedRealtime;

    // Argument helpers -------------------------------------------------------------------------------------------

    public string? Str(string key) {
        var t = Args[key];
        return t == null || t.Type == JTokenType.Null ? null : t.ToString();
    }

    public string RequireStr(string key) =>
        Str(key) ?? throw new HarnessException("bad_args", $"Missing required string argument '{key}'");

    public float? Float(string key) {
        var t = Args[key];
        if (t == null || t.Type == JTokenType.Null || (t.Type == JTokenType.String && ((string?) t)?.Trim().Length == 0)) return null;
        try {
            return t.Value<float>();
        } catch (Exception) {
            throw new HarnessException("bad_args", $"Argument '{key}' must be a number");
        }
    }

    public int? Int(string key) {
        var t = Args[key];
        if (t == null || t.Type == JTokenType.Null || (t.Type == JTokenType.String && ((string?) t)?.Trim().Length == 0)) return null;
        try {
            return t.Value<int>();
        } catch (Exception) {
            throw new HarnessException("bad_args", $"Argument '{key}' must be an integer");
        }
    }

    public bool? Bool(string key) {
        var t = Args[key];
        if (t == null || t.Type == JTokenType.Null || (t.Type == JTokenType.String && ((string?) t)?.Trim().Length == 0)) return null;
        try {
            return t.Value<bool>();
        } catch (Exception) {
            throw new HarnessException("bad_args", $"Argument '{key}' must be a boolean");
        }
    }
}

/// <summary>
/// A command handler is a coroutine running on the Unity main thread. It sets <see cref="CommandRequest.Result"/>
/// (or throws <see cref="HarnessException"/>) and may yield to wait for frames / YieldInstructions.
/// </summary>
internal delegate IEnumerator CommandHandler(CommandRequest request);

internal sealed class CommandInfo {
    public string Name { get; }
    public string Description { get; }
    public CommandHandler Handler { get; }

    public CommandInfo(string name, string description, CommandHandler handler) {
        Name = name;
        Description = description;
        Handler = handler;
    }
}

/// <summary>
/// Registry of commands and the main-thread runner that executes them with exception isolation and timeouts.
/// </summary>
internal sealed class CommandDispatcher {
    private readonly Dictionary<string, CommandInfo> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly MonoBehaviour _host;
    private readonly BepInEx.Logging.ManualLogSource _logger;

    public CommandDispatcher(MonoBehaviour host, BepInEx.Logging.ManualLogSource logger) {
        _host = host;
        _logger = logger;
    }

    public IEnumerable<CommandInfo> Commands => _commands.Values;

    /// <summary>Called (exceptions swallowed) for every command that starts executing; used by the status overlay.</summary>
    public Action<string, JObject>? OnExecute { get; set; }

    /// <summary>Central pre-execution check (SaveGuard): throws HarnessException to refuse a command before its handler runs, whatever its args.</summary>
    public Action<CommandRequest>? PreGuard { get; set; }

    public void Register(string name, string description, CommandHandler handler) {
        _commands[Normalize(name)] = new CommandInfo(Normalize(name), description, handler);
    }

    /// <summary>Registers a handler that completes within a single frame.</summary>
    public void RegisterSync(string name, string description, Func<CommandRequest, JToken> handler) {
        Register(name, description, req => SyncWrapper(req, handler));
    }

    private static IEnumerator SyncWrapper(CommandRequest req, Func<CommandRequest, JToken> handler) {
        req.Result = handler(req);
        yield break;
    }

    /// <summary>Accepts "scene/load", "scene.load" and "/scene/load" spellings.</summary>
    public static string Normalize(string name) => name.Trim().Trim('/').Replace('.', '/').ToLowerInvariant();

    /// <summary>
    /// Starts executing a command. <paramref name="onDone"/> is invoked exactly once on the main thread with the
    /// response JSON object.
    /// </summary>
    public void Execute(CommandRequest request, Action<JObject> onDone) {
        try {
            OnExecute?.Invoke(request.Command, request.Args);
        } catch (Exception) {
            // observers must never break command execution
        }

        if (!_commands.TryGetValue(Normalize(request.Command), out var info)) {
            onDone(ErrorResponse(request, "unknown_command",
                $"Unknown command '{request.Command}'. Use command 'help' to list commands."));
            return;
        }

        try {
            PreGuard?.Invoke(request);
        } catch (Exception e) {
            onDone(ExceptionResponse(request, e));
            return;
        }

        _host.StartCoroutine(Run(request, info, onDone));
    }

    private IEnumerator Run(CommandRequest request, CommandInfo info, Action<JObject> onDone) {
        IEnumerator inner;
        try {
            inner = info.Handler(request);
        } catch (Exception e) {
            onDone(ExceptionResponse(request, e));
            yield break;
        }

        // Manually step the handler so exceptions can be caught (Unity coroutines cannot be try/caught).
        // Nested IEnumerators are flattened with an explicit stack.
        var stack = new Stack<IEnumerator>();
        stack.Push(inner);
        while (stack.Count > 0) {
            if (request.ElapsedSeconds > request.TimeoutSeconds) {
                request.Cancelled = true;
                onDone(ErrorResponse(request, "timeout",
                    $"Command '{request.Command}' did not complete within {request.TimeoutSeconds:0.#}s on the main thread"));
                yield break;
            }

            object? current;
            bool moved;
            try {
                var top = stack.Peek();
                moved = top.MoveNext();
                current = moved ? top.Current : null;
            } catch (Exception e) {
                onDone(ExceptionResponse(request, e));
                yield break;
            }

            if (!moved) {
                stack.Pop();
                continue;
            }

            if (current is IEnumerator nested) {
                stack.Push(nested);
                continue;
            }

            yield return current;
        }

        onDone(new JObject {
            ["id"] = request.Id,
            ["ok"] = true,
            ["result"] = request.Result ?? new JObject(),
            ["durationMs"] = (int) (request.ElapsedSeconds * 1000)
        });
    }

    private JObject ExceptionResponse(CommandRequest request, Exception e) {
        if (e is HarnessException he) {
            var resp = ErrorResponse(request, he.Code, he.Message);
            if (he.Details != null) resp["error"]!["details"] = he.Details;
            return resp;
        }

        _logger.LogWarning($"Command '{request.Command}' threw: {e}");
        var r = ErrorResponse(request, "exception", $"{e.GetType().Name}: {e.Message}");
        r["error"]!["stack"] = e.StackTrace;
        return r;
    }

    public static JObject ErrorResponse(CommandRequest request, string code, string message) {
        return new JObject {
            ["id"] = request.Id,
            ["ok"] = false,
            ["error"] = new JObject { ["code"] = code, ["message"] = message },
            ["durationMs"] = (int) (request.ElapsedSeconds * 1000)
        };
    }
}
