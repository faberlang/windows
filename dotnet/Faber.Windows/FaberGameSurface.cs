using System.Diagnostics;

namespace Faber.Windows;

/// <summary>
/// High-frequency frame clock, input snapshot, and packed <c>list&lt;float&gt;</c> draw-command
/// receiver backing <c>windows:game/*</c> routes for WinUI 3 / Win2D / Direct3D / WebView2 hosts.
/// </summary>
public sealed class FaberGameSurface
{
    public const int CmdClear = 1;
    public const int CmdFillRect = 2;
    public const int CmdFillCircle = 3;
    public const int CmdStrokeLine = 4;
    public const int CmdDrawSprite = 5;
    public const int CmdStrokeRect = 6;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTime;
    private double _deltaSecs = 1.0 / 60.0;
    private double _fps = 60.0;
    private long _frameIndex;
    private readonly HashSet<string> _keysDown = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<long> _keyCodesDown = [];
    private double[] _mouseState = [0, 0, 0, 0, 0, 0];
    private readonly double[][] _gamepads = [[0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0, 0]];
    private double[] _latestDrawCommands = [];
    private readonly List<DrawTextCommand> _textCommands = [];

    public string Title { get; set; } = "Faber Game";
    public double ViewportWidth { get; set; } = 1280.0;
    public double ViewportHeight { get; set; } = 720.0;
    public double DpiScale { get; set; } = 1.0;
    public bool QuitRequested { get; private set; }
    public string TickRoute { get; set; } = string.Empty;

    public double DeltaSecs => _deltaSecs;
    public double ElapsedSecs => _clock.Elapsed.TotalSeconds;
    public long FrameIndex => _frameIndex;
    public double Fps => _fps;
    public ReadOnlySpan<double> LatestDrawCommands => _latestDrawCommands;
    public IReadOnlyList<DrawTextCommand> LatestTextCommands => _textCommands;

    public event Action<ReadOnlyMemory<double>>? FrameSubmitted;
    public event Action<double, double, double>? ToneRequested;
    public event Action<ReadOnlyMemory<double>>? PcmRequested;

    /// <summary>Advance frame timing before invoking Faber's <c>tick</c> or <c>windows:game</c> callback.</summary>
    public double BeginFrame(double? fixedDeltaSecs = null)
    {
        var now = _clock.Elapsed.TotalSeconds;
        _deltaSecs = fixedDeltaSecs ?? Math.Clamp(now - _lastFrameTime, 1e-6, 0.1);
        _lastFrameTime = now;
        _frameIndex++;
        var instFps = 1.0 / _deltaSecs;
        _fps = _fps * 0.9 + instFps * 0.1;
        _textCommands.Clear();
        return _deltaSecs;
    }

    public void SetKey(string name, int virtualKeyCode, bool isDown)
    {
        if (isDown)
        {
            _keysDown.Add(name);
            if (!_keyCodesDown.Contains(virtualKeyCode)) _keyCodesDown.Add(virtualKeyCode);
        }
        else
        {
            _keysDown.Remove(name);
            _keyCodesDown.Remove(virtualKeyCode);
        }
    }

    public bool IsKeyDown(string name) => _keysDown.Contains(name);

    public long[] PressedKeyCodes() => [.. _keyCodesDown];

    public void SetMouse(double x, double y, double dx, double dy, int buttonsMask, double wheelDelta)
    {
        _mouseState = [x, y, dx, dy, buttonsMask, wheelDelta];
    }

    public double[] MouseState() => [.. _mouseState];

    public void SetGamepad(int index, double lx, double ly, double rx, double ry, double lt, double rt, int buttonsMask)
    {
        if (index < 0 || index >= _gamepads.Length) return;
        _gamepads[index] = [lx, ly, rx, ry, lt, rt, buttonsMask];
    }

    public double[] GamepadState(int index)
        => index >= 0 && index < _gamepads.Length ? [.. _gamepads[index]] : [0, 0, 0, 0, 0, 0, 0];

    public void SubmitDrawCommands(double[] packedCommands)
    {
        _latestDrawCommands = packedCommands;
        FrameSubmitted?.Invoke(packedCommands);
    }

    public void AddDrawText(string text, double x, double y, double size, string hexColor)
    {
        _textCommands.Add(new DrawTextCommand(text, x, y, size, hexColor));
    }

    public void RequestTone(double freqHz, double durationSecs, double gain)
        => ToneRequested?.Invoke(freqHz, durationSecs, gain);

    public void RequestPcm(double[] samples)
        => PcmRequested?.Invoke(samples);

    public void RequestQuit() => QuitRequested = true;
}

public sealed record DrawTextCommand(string Text, double X, double Y, double Size, string HexColor);
