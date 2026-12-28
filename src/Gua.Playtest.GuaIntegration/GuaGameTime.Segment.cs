using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Runtime;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

public sealed partial class GuaGameTime
{
    /// <summary>Only a finite, explicitly permitted semantic button interval.
    /// The SDK schedules the Set and Release. Its simulation clock advances only
    /// after a correlated successful Set and a published game_time_v1 step.</summary>
    public sealed class StepHost : IGuaTimedSegmentHost
    {
        private readonly GuaGameTime time;
        private readonly int maxNodes;
        private readonly Func<JsonElement>? projection;
        private readonly HashSet<string> allowed;
        private readonly Dictionary<ulong, (ulong Revision, bool Hold)> pending = [];
        private JsonElement? basis;
        private ulong origin, cleanupId;
        private Task? advance;
        private CancellationToken execution, dispatchClosed;
        private CancellationTokenSource? window, cleanup;
        private long cleanupMilliseconds;
        private bool cleaning, active;
        private bool neutral = true;

        public StepHost(GuaGameTime time, IEnumerable<string> buttons, int maxNodes, Func<JsonElement>? projection = null)
        {
            if (!time.Stepping || maxNodes <= 0) throw new ArgumentException("StepModeRequired");
            this.time = time;
            this.maxNodes = maxNodes;
            this.projection = projection;
            allowed = new(buttons, StringComparer.Ordinal);
        }

        public bool OrderedApplication => true; // only one outstanding ordinary input
        public bool ApplicationTimes => false;
        public bool SameTickApplication => false;
        public string? SimulationScope => time.Active ? string.Join(",", time.Settings.RequiredScope!) : null;
        public string? ExecutionFailureCode => !time.Active ? "time-control-lost" : null;
        public double SimulationMilliseconds
        {
            get
            {
                if (advance is not { IsCompleted: true } step) return 0;
                step.GetAwaiter().GetResult();
                return checked(time.current!.GameUs - origin) / 1000d;
            }
        }

        internal void Bind(CancellationToken token, CancellationToken goal) => (execution, dispatchClosed) = (token, goal);

        public GuaTimedSegmentResult? LastResult { get; private set; }

        public GuaTimedSegment Hold(string target, long windowMs, long cleanupMs)
        {
            if (!time.Active || !allowed.Contains(target) || windowMs <= cleanupMs || cleanupMs <= 0 ||
                (long)time.TickUs! * time.Settings.StepTicks is not { } us || us % 1000 != 0)
                throw time.Refuse("input");
            var duration = us / 1000;
            long executionMs = Math.Min(59999, windowMs - cleanupMs);
            if (executionMs <= duration) throw time.Refuse("input");
            var segment = new GuaTimedSegment(1, duration, 0, executionMs, cleanupMs, [
                new(0, GuaGameInputKind.Semantic, GuaGameInputOperation.Set, target,
                    JsonSerializer.SerializeToElement(true), checked((uint)executionMs + 1), SemanticValueType: GuaGameInputValueType.Button),
                new(duration, GuaGameInputKind.Semantic, GuaGameInputOperation.Release, target)
            ], GuaSegmentClock.Simulation);
            GuaTimedSegmentFile.Validate(segment);
            return segment;
        }

        public ValueTask<ReplayReceipt> PlayHoldAsync(string target, long windowMs, long cleanupMs,
            IReplayCalls calls, CancellationToken token)
        {
            var segment = Hold(target, windowMs, cleanupMs);
            return GuaTimedReplay.PlaySegmentAsync(this, calls, 2, () => segment,
                () => Supports(segment) ? ReplayCheck.Approved : ReplayCheck.Unsupported,
                new(segment.DurationMilliseconds, 0, cleanupMs, GuaSegmentClock.Simulation, false, false),
                null, result => LastResult = result, token);
        }
        private CancellationToken Token => (cleaning ? cleanup : window)!.Token;

        public bool Supports(GuaTimedSegment segment) =>
            time.Active && segment.Clock == GuaSegmentClock.Simulation &&
            !segment.RequireApplicationTimes && !segment.RequireSameTickApplication &&
            segment.DurationMilliseconds * 1000 == (long)time.TickUs! * time.Settings.StepTicks &&
            segment.Inputs is [
                { Kind: GuaGameInputKind.Semantic, Operation: GuaGameInputOperation.Set, OffsetMilliseconds: 0,
                  Value.ValueKind: JsonValueKind.True, SemanticValueType: GuaGameInputValueType.Button } hold,
                { Kind: GuaGameInputKind.Semantic, Operation: GuaGameInputOperation.Release, LeaseMilliseconds: 0 } release] &&
            release.OffsetMilliseconds == segment.DurationMilliseconds && allowed.Contains(hold.Target) && release.Target == hold.Target &&
            segment.Inputs.All(i => i is { Sensitive: false, SecretKey: null, DeviceIndex: 0, X: 0, Y: 0 });

        private ulong Revision(JsonElement map, string target)
        {
            var json = map.GetRawText();
            if (!GuaDistribution.ValidateJson("game-input-actions-v2.schema.json", json) &&
                !GuaDistribution.ValidateJson("game-input-actions.schema.json", json)) throw time.Refuse("input");
            return GuardedGameInput.ResolveRevision(map, GameInputVerb.Hold, target, basis, time.acquisition!.Epoch, maxNodes)
                ?? throw time.Refuse("input");
        }

        public async ValueTask CheckButtonAsync(string target, CancellationToken token)
        {
            if (!time.Active || !allowed.Contains(target)) throw time.Refuse("input");
            await time.gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var map = await time.channel.ExchangeAsync(Command("get_game_input_actions"), token).ConfigureAwait(false);
                basis = projection?.Invoke() ?? map;
                Revision(map, target);
            }
            finally { time.gate.Release(); }
        }

        public void Begin(GuaTimedSegment segment)
        {
            if (active || !neutral || !Supports(segment)) throw time.Refuse("input");
            GuaTimedSegmentFile.Validate(segment);
            execution.ThrowIfCancellationRequested();
            window = CancellationTokenSource.CreateLinkedTokenSource(execution, time.closing.Token);
            window.CancelAfter(TimeSpan.FromMilliseconds(segment.ExecutionTimeoutMilliseconds));
            cleanupMilliseconds = segment.CleanupTimeoutMilliseconds;
            cleaning = false;
            advance = null;
            origin = time.current!.GameUs;
            active = true;
            if (projection is not null) basis = projection();
        }

        private JsonObject Guard(string type, ulong revision)
        {
            var request = Command(type);
            request["expectedSessionEpoch"] = time.acquisition!.Epoch;
            request["expectedRevision"] = revision;
            request["expectedProfile"] = 0; // Debug owner, never changes the observation profile
            return request;
        }

        // These synchronous SDK callbacks execute on the Runner pump. Take the
        // gate synchronously so the final admission guard stays on that owner.
        private JsonElement Exchange(JsonObject request, Action? boundary = null)
            => time.channel.ExchangeAsync(request, Token, boundary).AsTask().GetAwaiter().GetResult();
        private static ulong Id(JsonElement reply) => reply.GetProperty("requestId").GetUInt64() is > 0 and <= 9007199254740991
            ? reply.GetProperty("requestId").GetUInt64() : throw new InvalidDataException("InputReceiptInvalid");

        public ulong Send(GuaTimedInput input, JsonElement? secret, Action verifySendBoundary)
        {
            if (!active || cleaning || pending.Count != 0 || secret is not null || !allowed.Contains(input.Target))
                throw time.Refuse("input");
            time.gate.Wait(Token);
            try
            {
                time.VerifyLockedAsync(Token).AsTask().GetAwaiter().GetResult();
                var map = Exchange(Command("get_game_input_actions"));
                var revision = Revision(map, input.Target);
                bool hold = input.Operation == GuaGameInputOperation.Set;
                var request = Guard(hold ? "guarded_set_game_input_action" : "guarded_release_game_input_action", revision);
                request["actionId"] = input.Target;
                if (hold)
                {
                    request["value"] = true;
                    request["leaseMs"] = input.LeaseMilliseconds == 0 ? 5000u : input.LeaseMilliseconds;
                    request["sensitive"] = false;
                    request["confirmed"] = false;
                }
                var id = Id(Exchange(request, verifySendBoundary));
                pending.Add(id, (revision, hold));
                neutral = false;
                return id;
            }
            finally { time.gate.Release(); }
        }

        public GuaTimedCompletion? Poll(ulong requestId)
        {
            var ordinary = pending.TryGetValue(requestId, out var sent);
            if (!ordinary && (!cleaning || requestId != cleanupId)) throw time.Refuse("input");
            var poll = ordinary ? Guard("guarded_poll_game_input", sent.Revision) : Command("poll_game_input");
            poll["requestId"] = requestId;
            JsonElement result;
            time.gate.Wait(Token);
            try { result = Exchange(poll); }
            finally { time.gate.Release(); }
            if (ordinary && result.GetProperty("sessionEpoch").GetUInt64() != time.acquisition!.Epoch) throw time.Refuse("owner");
            if (!result.GetProperty("completed").GetBoolean()) return null;
            if (Id(result) != requestId) throw time.Refuse("input");
            var completion = new GuaTimedCompletion(result.GetProperty("succeeded").GetBoolean(), result.GetProperty("errorCode").GetInt32());
            pending.Remove(requestId);
            if (ordinary && sent.Hold && completion.Succeeded && !cleaning && !dispatchClosed.IsCancellationRequested)
                advance = time.StepAsync(Token).AsTask();
            return completion;
        }

        public ulong ReleaseAll()
        {
            if (!cleaning)
            {
                cleaning = true;
                cleanup = CancellationTokenSource.CreateLinkedTokenSource(time.closing.Token);
                cleanup.CancelAfter(TimeSpan.FromMilliseconds(cleanupMilliseconds));
            }
            time.gate.Wait(Token);
            try { return cleanupId = Id(Exchange(Command("release_all_game_inputs"))); }
            finally { time.gate.Release(); }
        }

        public bool IsNeutral
        {
            get
            {
                if (!cleaning) return neutral;
                time.gate.Wait(Token);
                try
                {
                    time.VerifyLockedAsync(Token).AsTask().GetAwaiter().GetResult();
                    var state = Exchange(Command("get_game_input_state"));
                    return neutral = pending.Count == 0 && state.GetProperty("schemaVersion").GetInt32() == 1 &&
                        state.GetProperty("held").GetArrayLength() == 0;
                }
                finally { time.gate.Release(); }
            }
        }

        public void End()
        {
            active = cleaning = false;
            window?.Dispose();
            cleanup?.Dispose();
        }
    }
}
