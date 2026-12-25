using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using Gua.Core;
using Gua.Runtime;

/// <summary>Only the rendered board reveals the initial side. No wall clock, keyboard or user profile.</summary>
public partial class Choice : Node
{
    private readonly GuaRuntime host = new();
    private readonly Button[] buttons = [new(), new()];
    private readonly string[] ids = ["left", "right"];
    private readonly Label title = new() { Position = new(44, 42), Size = new(712, 72), HorizontalAlignment = HorizontalAlignment.Center };
    private int first;
    private int correct;
    private StreamWriter? facts;
    private bool dispatched;
    private int Star => correct < 2 ? first : 1 - first;

    public override void _Ready()
    {
        string Env(string name) => System.Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);
        first = OS.GetCmdlineUserArgs() switch
        {
            ["first-left"] => 0,
            ["first-right"] => 1,
            [] => Random.Shared.Next(2),
            _ => throw new InvalidOperationException("Unexpected test arguments")
        };
        facts = new(new FileStream(Path.Combine(Env("FACTORY_SAVE_DIR"), "game.jsonl"),
            FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        title.AddThemeFontSizeOverride("font_size", 38);
        AddChild(title);
        for (int i = 0; i < buttons.Length; ++i)
        {
            var button = buttons[i];
            button.Position = new(48 + 368 * i, 158);
            button.Size = new(336, 205);
            button.AddThemeFontSizeOverride("font_size", 42);
            button.FocusMode = Control.FocusModeEnum.None;
            int side = i;
            button.Pressed += () =>
            {
                if (!dispatched) Log(new { kind = "manual", side });
                if (correct < 3 && Star == side) ++correct;
                UpdateBoard();
            };
            AddChild(button);
        }
        host.SetObservationProfile(GuaObservationProfile.Player);
        host.SetPlayerScreenshotEnabled(true);
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { }, GuaGameInputCapabilities.Semantic);
        host.PublishGameInputActions("choice", Array.Empty<GuaGameInputActionDescriptor>());
        UpdateBoard();
        Publish();
        if (!host.StartInspectorBridge(int.Parse(Env("GUA_BRIDGE_PORT"), CultureInfo.InvariantCulture)))
            throw new InvalidOperationException("BridgeStartFailed");
        Log(new { kind = "start", first });
    }

    private void Log(object item) => facts!.WriteLine(JsonSerializer.Serialize(item));

    private void UpdateBoard()
    {
        title.Text = correct switch { 3 => "Complete!", 2 => "Tap STAR once", _ => "Tap STAR twice" };
        for (int i = 0; i < buttons.Length; ++i)
        {
            buttons[i].Text = Star == i ? "STAR" : "MOON";
            buttons[i].Modulate = Star == i ? new Color(1, .82f, .38f) : new Color(.56f, .79f, 1);
            buttons[i].Disabled = correct == 3;
        }
    }

    private void Publish()
    {
        host.BeginFrame("choice");
        for (int i = 0; i < buttons.Length; ++i)
            host.RegisterNode(new(ids[i], "button", buttons[i].Text, new(48 + 368 * i, 158, 336, 205), Enabled: !buttons[i].Disabled));
        // The host-only counter is an authorized judgement read, never a Planner read.
        host.RegisterNode(new("score", "text", "Count", new(0, 0, 1, 1), Text: correct.ToString(CultureInfo.InvariantCulture)));
        host.EndFrame();
    }

    public override void _Process(double delta)
    {
        for (int i = 0; i < buttons.Length; ++i)
        {
            if (!host.TryConsumeAction(GuaActionType.Click, ids[i], out var click)) continue;
            int before = correct;
            dispatched = true;
            buttons[i].EmitSignal(BaseButton.SignalName.Pressed);
            dispatched = false;
            Publish();
            host.EmitActionResult(click, true);
            Log(new { kind = "click", click.RequestId, id = ids[i], before, correct, tick = Engine.GetProcessFrames() });
        }
        Publish();
        if (host.TryConsumeScreenshotRequest(out var request))
        {
            // Wait until the current board is drawn, including after a click.
            RenderingServer.FramePostDraw += Capture;
            void Capture()
            {
                RenderingServer.FramePostDraw -= Capture;
                if (!IsInsideTree()) return;
                using var image = GetViewport().GetTexture().GetImage();
                var pixels = image.SavePngToBuffer();
                host.TryCompleteScreenshot(request, GuaScreenshotAvailability.Available,
                    "data:image/png;base64," + Convert.ToBase64String(pixels), image.GetWidth(), image.GetHeight());
                Log(new { kind = "frame", correct, tick = Engine.GetProcessFrames(),
                    sha256 = Convert.ToHexString(SHA256.HashData(pixels)) });
            }
        }
    }

    public override void _ExitTree()
    {
        facts?.Dispose();
        host.Dispose();
    }
}
