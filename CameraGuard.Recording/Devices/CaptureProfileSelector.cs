namespace CameraGuard.Recording.Devices;

using CameraGuard.Recording.FFmpeg;

public sealed record CapturePlan(
    int CaptureWidth,
    int CaptureHeight,
    double CaptureFps,
    int OutputWidth,
    int OutputHeight,
    int OutputFps,
    string InputOptionName,
    string InputOptionValue,
    bool NeedsScale,
    bool NeedsFpsConversion,
    int Score);

public static class CaptureProfileSelector
{
    public static CapturePlan SelectBest(
        IReadOnlyList<VideoCapability> modes,
        int targetWidth,
        int targetHeight,
        int targetFps)
    {
        if (modes.Count == 0)
            throw new InvalidOperationException("A câmera não informou modos de captura utilizáveis.");

        var plans = modes.Select(mode => BuildPlan(mode, targetWidth, targetHeight, targetFps)).ToArray();
        return plans.OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.CaptureWidth * x.CaptureHeight)
                    .ThenByDescending(x => x.CaptureFps)
                    .First();
    }

    private static CapturePlan BuildPlan(VideoCapability mode, int tw, int th, int tfps)
    {
        // DirectShow costuma reportar resolução fixa (min=max) com faixa de FPS.
        // Quando vier uma faixa real, preferimos o alvo se estiver dentro dela; caso contrário,
        // usamos o limite mais próximo e normalizamos no filtro de saída.
        var width = PickDimension(tw, mode.MinWidth, mode.MaxWidth);
        var height = PickDimension(th, mode.MinHeight, mode.MaxHeight);
        var fps = Math.Clamp((double)tfps, mode.MinFps, mode.MaxFps);

        var exactResolution = width == tw && height == th;
        var exactFps = Math.Abs(fps - tfps) < 0.01;
        var aspectError = Math.Abs((width / (double)height) - (tw / (double)th));
        var pixelRatio = Math.Min(1.0, (width * height) / (double)(tw * th));

        var score = 0;
        if (exactResolution) score += 10_000;
        if (exactFps) score += 2_000;
        if (mode.IsFixedResolution) score += 500;
        if (mode.InputOptionName.Equals("vcodec", StringComparison.OrdinalIgnoreCase) &&
            mode.InputOptionValue.Contains("mjpeg", StringComparison.OrdinalIgnoreCase)) score += 150;

        score += (int)(pixelRatio * 1000);
        score -= (int)(aspectError * 1000);
        score -= (int)(Math.Abs(fps - tfps) * 20);

        return new CapturePlan(
            CaptureWidth: width,
            CaptureHeight: height,
            CaptureFps: fps,
            OutputWidth: tw,
            OutputHeight: th,
            OutputFps: tfps,
            InputOptionName: mode.InputOptionName,
            InputOptionValue: mode.InputOptionValue,
            NeedsScale: !exactResolution,
            NeedsFpsConversion: !exactFps,
            Score: score);
    }

    private static int PickDimension(int target, int min, int max)
    {
        if (min == max) return min;
        return Math.Clamp(target, min, max);
    }
}
