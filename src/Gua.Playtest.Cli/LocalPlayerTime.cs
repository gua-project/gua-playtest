using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

// One launch, one profile negotiation. Do not probe a guessed Debug port or
// retry an authenticated session as a legacy connection.
internal sealed class LocalPlayerTime(Uri player, int? explicitPort)
{
    internal LocalPlaytestLaunch Launch { get; } = new(player, explicitPort);
    private volatile string? failure;
    private bool? authenticated;
    internal bool Buttons { get; set; }
    internal bool Keyboard { get; set; }
    internal bool Hold { get; set; }

    internal void Verify(IOwnedProcessIdentity process)
    {
        var reason = WindowsBridgeOwner.CheckPair(player.Port, Launch.Endpoint.Port, process);
        if (reason is "startup-timeout" or "player-missing" or "control-missing")
        {
            failure = reason;
            throw new ConnectionNotReadyException();
        }
        if (reason is not null) Reject(reason);
        if (failure is "startup-timeout" or "player-missing" or "control-missing") failure = null;
    }

    internal void VerifyPeer(IOwnedProcessIdentity process, int sourcePort)
    {
        if (!WindowsBridgeOwner.OwnsConnection(Launch.Endpoint.Port, sourcePort, process)) Reject("different-process");
    }

    internal void RecordIdentityTimeout() => failure = "startup-timeout";

    internal void Reject(string code)
    {
        failure = code;
        throw new InvalidOperationException("LocalPlaytestRejected");
    }

    internal void Bind(BridgeSessionIdentity identity)
    {
        if (identity.Profile != "player" || identity.HasGameTime) Reject("profile");
        if (authenticated.HasValue && authenticated != identity.HasLocalPlaytest) Reject("authentication");
        if (!identity.HasLocalPlaytest && (Launch.Automatic || Hold)) Reject("host-required");
        if (Buttons && !identity.HasSemanticInput || Keyboard && !identity.HasRawKeyboard ||
            (Buttons || Keyboard) && (!identity.HasGuardedDispatch || identity.HasLocalPlaytest && !identity.HasInputLease))
            Reject("input");
        authenticated = identity.HasLocalPlaytest;
    }

    internal (Uri Endpoint, string? Key) Control() =>
        Launch.Control(authenticated ?? throw new InvalidOperationException("LocalPlaytestNotIdentified"));

    internal LocalPlaytestDiagnostic? Diagnostic(GameTimeReport? time, RunEvent result, PreparationCode? preparation = null)
    {
        if (result.Reason == RunReason.Cancelled) return null;
        // A probe reported only a temporary absence. The lifecycle trace can
        // subsequently prove the process exited before there was another probe.
        if (preparation == PreparationCode.ProcessExited) return new("game-exited");
        var code = Launch.Conflict ?? failure ?? time?.Diagnostic;
        if (code is null && result.Phase == RunPhase.Preparation && time?.AppliedMode is null)
            code = result.Reason == RunReason.PreparationTimeout ? "startup-timeout" : "startup-failed";
        return code is null ? null : new(code);
    }
}

// Only finite local diagnostics leave the launcher. Never include exception
// messages, command lines, authentication material or Debug response bodies.
internal sealed record LocalPlaytestDiagnostic(string Code)
{
    public string Hint => Code switch
    {
        "player-port-conflict" => "Free the Player port or change connection.endpoint.",
        "control-port-conflict" or "port-conflict" => "Free the control port or omit controlPort on a paired host. Use distinct ports.",
        "different-process" => "Launch the game executable directly. Both listeners must belong to its PID.",
        "non-loopback" => "Bind both game listeners only to 127.0.0.1.",
        "player-missing" => "Start the Player listener using GUA_BRIDGE_PORT and GUA_OBSERVATION_PROFILE=player.",
        "control-missing" or "host-required" => "Use a development or QA game with start_local_playtest and a registered simulation. Set controlPort only for a known separate listener.",
        "startup-timeout" or "timeout" => "Check game startup and bridge readiness. Increase prepareTimeoutMilliseconds or waitTimeoutMilliseconds for a slow start.",
        "game-exited" or "startup-failed" => "Check the game executable, working directory, startup logs and playtest adapter.",
        "profile" => "Keep the observation listener in Player mode. Enable control only on the separate development or QA listener.",
        "authentication" => "Start both listeners from this launch. Pass the fresh control key only to the paired adapter.",
        "source" => "Use the same game context for observation and control. Check the explicit control port.",
        "epoch" => "Restart the run after the game session or scene reset has finished.",
        "scope" or "unsupported" => "Register the requested simulation scope and game_time_v1 on the control listener.",
        "step" => "Check pause, step, frame publication and the maximum step tick count.",
        "scale" => "Check the registered scale range and resume capability.",
        "lease" => "Set a game lease longer than preparation after acquisition, the run and cleanup.",
        "input" => "Register and allow the requested Player inputs with guarded dispatch on both listeners.",
        "owner" => "Check the Debug control profile and release any previous time owner before restarting.",
        "recovery" or "clock" => "Check lease ownership, game tick publication and input cleanup before restarting.",
        _ => "Check the control listener, game_time_v1 protocol and game startup logs."
    };
}
