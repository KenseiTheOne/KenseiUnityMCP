using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Kensei.UnityMcp.Tools;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// Runs <c>tools/call</c> requests on the main thread and tracks the calls in flight, so that calls of
    /// <see cref="UnityToolAttribute.CarryOverReload"/> tools survive a domain reload: they are persisted before
    /// it and resumed after it, with the result delivered through the server's completed queue.
    /// </summary>
    internal sealed class Dispatcher
    {
        const int MaxStackLines = 10;

        readonly ToolRegistry _registry;
        readonly Action<JToken, JObject> _deliverResumed;
        readonly List<InFlight> _inFlight = new List<InFlight>(); // main thread only

        public Dispatcher(ToolRegistry registry, Action<JToken, JObject> deliverResumed)
        {
            _registry = registry;
            _deliverResumed = deliverResumed;
        }

        /// <summary>Thread-safe.</summary>
        public void Enqueue(JToken id, string tool, JObject arguments, Action<JObject> reply)
        {
            var startedAt = DateTime.UtcNow;
            MainThread.Post(() => Start(id, tool, arguments, false, startedAt, reply));
        }

        /// <summary>Main thread. Removes the carryable in-flight calls and returns their persistable records.</summary>
        public JArray TakeCarryable()
        {
            var carried = _inFlight.Where(f => f.Tool.CarryOverReload).ToList();
            foreach (var f in carried) _inFlight.Remove(f);
            return new JArray(carried.Select(f => new JObject
            {
                ["id"] = f.Id.DeepClone(),
                ["tool"] = f.Tool.Name,
                ["args"] = f.Arguments?.DeepClone(),
                ["startedAt"] = f.StartedAtUtc.ToString("o", CultureInfo.InvariantCulture),
            }));
        }

        /// <summary>Main thread. Finishes calls carried over from the previous domain.</summary>
        public void Resume(JArray carried)
        {
            foreach (var record in carried.OfType<JObject>())
            {
                var id = record["id"];
                var startedAt = DateTime.TryParse((string)record["startedAt"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : DateTime.UtcNow;
                Start(id, (string)record["tool"], record["args"] as JObject, true, startedAt,
                    response => _deliverResumed(id, response));
            }
        }

        void Start(JToken id, string toolName, JObject arguments, bool resumed, DateTime startedAt, Action<JObject> reply)
        {
            if (!_registry.TryGet(toolName, out var tool))
            {
                reply(Messages.Error(id, Messages.ErrorCodes.UnknownTool, $"unknown tool '{toolName}'"));
                return;
            }

            // The bridge's timer starts before ours, so by now it has reported a timeout: running the call would act
            // with nobody waiting and could duplicate a retry.
            if (!resumed && DateTime.UtcNow - startedAt > TimeSpan.FromMilliseconds(tool.TimeoutMs))
            {
                reply(Messages.Error(id, Messages.ErrorCodes.Timeout,
                    $"'{toolName}' waited longer than its {tool.TimeoutMs} ms timeout for the main thread; dropped without running"));
                return;
            }

            var call = new ToolCall(id?.ToString(), resumed, startedAt);
            object[] bound;
            try
            {
                bound = tool.BindArguments(arguments, call);
            }
            catch (InvalidParamsException e)
            {
                reply(Messages.Error(id, Messages.ErrorCodes.InvalidParams, e.Message));
                return;
            }

            var flight = new InFlight { Id = id, Tool = tool, Arguments = arguments, StartedAtUtc = startedAt };
            _ = Run(flight, bound, reply);
        }

        async Task Run(InFlight flight, object[] bound, Action<JObject> reply)
        {
            _inFlight.Add(flight);
            JObject response;
            using (MainThread.KeepAwake())
            {
                try
                {
                    var result = await flight.Tool.Invoke(bound);
                    response = Messages.Ok(flight.Id, result.ToJson());
                }
                catch (ToolException e)
                {
                    response = Messages.Ok(flight.Id, ToolResult.Error(e.Message).ToJson());
                }
                catch (InvalidParamsException e)
                {
                    response = Messages.Error(flight.Id, Messages.ErrorCodes.InvalidParams, e.Message);
                }
                catch (ToolBusyException e)
                {
                    response = Messages.Error(flight.Id, Messages.ErrorCodes.Busy, e.Message);
                }
                catch (Exception e)
                {
                    response = Messages.Ok(flight.Id, ToolResult.Error(ResultFormatter.DescribeException(e, MaxStackLines)).ToJson());
                }
            }
            // A call taken by TakeCarryable is answered by the next domain, not here.
            if (_inFlight.Remove(flight)) reply(response);
        }

        sealed class InFlight
        {
            public JToken Id;
            public ToolDescriptor Tool;
            public JObject Arguments;
            public DateTime StartedAtUtc;
        }
    }
}
