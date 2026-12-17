using System.Globalization;
using CameraGuard.Core.Configuration;
using CameraGuard.Recording.Devices;




namespace CameraGuard.Recording.FFmpeg;




public static class FfmpegCaptureCommandBuilder
{
    public static IReadOnlyList<string> Build(
        AppSettings settings,
        CaptureDevice camera,
        CaptureDevice? microphone,
        CapturePlan plan,
        EncoderChoice encoder,
        string epochDirectory)
    {
        Directory.CreateDirectory(epochDirectory);
        var r = settings.Recording;
        var surveillanceMode = string.Equals(r.QualityPreset, "surveillance", StringComparison.OrdinalIgnoreCase);
        var compressedCapture = plan.InputOptionValue.Contains("mjpeg", StringComparison.OrdinalIgnoreCase);

        // DirectShow pode reservar muito mais memória do que o bitrate final sugere, pois a
        // fila contém pacotes de captura antes da compressão. No perfil CFTV/PC fraco usamos
        // uma janela curta: suficiente para absorver pequenos solavancos sem transformar RAM
        // em buffer de segundos. MJPEG precisa de menos rtbuf que captura não comprimida.
        var queueSize = surveillanceMode && r.LowMemoryMode ? "16" : r.LowMemoryMode ? "32" : "128";
        var realtimeBuffer = surveillanceMode && r.LowMemoryMode
            // Campo 29/09: 8 MiB saturou repetidamente (90–101%) na Fifine K420
            // com libx264, causando frame drops. 16/24 MiB ainda são pequenos perto
            // do processo total e dão folga para picos sem voltar aos 64 MiB antigos.
            ? (compressedCapture ? "16M" : "24M")
            : r.LowMemoryMode ? "24M" : "64M";
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y"
        };
        // FFmpeg cria por padrão uma pool de filtros com o número de CPUs disponíveis.
        // Para 720p/20 FPS no modo PC fraco, uma thread evita pools desnecessárias e
        // reduz memória residente; o teste físico confirmará folga de CPU suficiente.
        if (r.LowMemoryMode)
            args.AddRange(["-filter_threads", "1"]);

        args.AddRange([
            "-thread_queue_size", queueSize,
            "-f", "dshow",
            // Algumas webcams/UVC entregam PTS DirectShow incompatíveis com o ritmo físico
            // (ex.: 30 fps reais carimbados como 20 fps). O wallclock mantém vídeo/áudio
            // e PROGRAM-DATE-TIME na mesma base temporal.
            "-use_video_device_timestamps", "false",
            "-rtbufsize", realtimeBuffer,
            "-framerate", plan.CaptureFps.ToString("0.###", CultureInfo.InvariantCulture),
            "-video_size", $"{plan.CaptureWidth}x{plan.CaptureHeight}"
        ]);




        if (!string.IsNullOrWhiteSpace(plan.InputOptionName) &&
            !string.IsNullOrWhiteSpace(plan.InputOptionValue))
        {
            args.Add($"-{plan.InputOptionName}");
            args.Add(plan.InputOptionValue);
        }




        // DirectShow precisa do índice quando existem dispositivos com o mesmo nome.
        // O valor 0 é também o default e é seguro para dispositivos únicos/alternative names.
        args.Add("-video_device_number");
        args.Add(camera.DeviceNumber.ToString(CultureInfo.InvariantCulture));
        if (microphone is not null)
        {
            args.Add("-audio_device_number");
            args.Add(microphone.DeviceNumber.ToString(CultureInfo.InvariantCulture));
        }




        args.Add("-i");
        args.Add(BuildDirectShowInput(camera, microphone));




        var videoFilters = BuildVideoFilters(plan, r);
        if (!string.IsNullOrWhiteSpace(videoFilters))
        {
            args.Add("-vf");
            args.Add(videoFilters);
        }




        args.AddRange(encoder.BuildArguments(r));




        if (microphone is not null && r.AudioEnabled)
        {
            args.AddRange(["-c:a", "aac", "-b:a", $"{r.AudioBitrateKbps}k", "-ac", r.AudioChannels.ToString(), "-ar", "48000"]);
        }
        else
        {
            args.Add("-an");
        }




        var keyframeSeconds = r.AdaptiveRecordingEnabled
            ? Math.Clamp(r.AdaptiveKeyframeSeconds, 1, Math.Max(1, r.FragmentSeconds))
            : Math.Min(2, Math.Max(1, r.FragmentSeconds));
        var gop = Math.Max(1, plan.OutputFps * keyframeSeconds);




        if (r.AdaptiveRecordingEnabled)
            args.AddRange(["-fps_mode:v", "vfr"]);
        else
            args.AddRange(["-r", plan.OutputFps.ToString(CultureInfo.InvariantCulture)]);




        args.AddRange([
            "-g", gop.ToString(CultureInfo.InvariantCulture),
            "-keyint_min", (r.AdaptiveRecordingEnabled ? 1 : gop).ToString(CultureInfo.InvariantCulture)
        ]);
        if (!r.AdaptiveRecordingEnabled)
            args.AddRange(["-sc_threshold", "0"]);




        args.AddRange([
            "-force_key_frames", $"expr:gte(t,n_forced*{keyframeSeconds})",
            "-hls_time", r.FragmentSeconds.ToString(CultureInfo.InvariantCulture),
            "-hls_playlist_type", "event",
            "-hls_segment_type", "fmp4",
            "-hls_fmp4_init_filename", Path.Combine(epochDirectory, "init.mp4"),
            "-hls_segment_filename", Path.Combine(epochDirectory, "seg_%06d.m4s"),
            "-hls_flags", "independent_segments+temp_file+program_date_time",
            Path.Combine(epochDirectory, "epoch.m3u8")
        ]);




        return args;
    }




    private static string BuildDirectShowInput(CaptureDevice camera, CaptureDevice? microphone)
    {
        var input = $"video={camera.DirectShowId}";
        if (microphone is not null) input += $":audio={microphone.DirectShowId}";
        return input;
    }




    private static string BuildVideoFilters(CapturePlan plan, RecordingSettings settings)
    {
        var filters = new List<string>();
        var surveillanceMode = string.Equals(settings.QualityPreset, "surveillance", StringComparison.OrdinalIgnoreCase);




        if (plan.NeedsScale)
        {
            filters.Add($"scale={plan.OutputWidth}:{plan.OutputHeight}:force_original_aspect_ratio=decrease");
            filters.Add($"pad={plan.OutputWidth}:{plan.OutputHeight}:(ow-iw)/2:(oh-ih)/2:black");
        }




        // No modo adaptativo a normalização temporal é obrigatória mesmo quando o
        // capability probe afirma que o FPS solicitado é nativo. Algumas webcams variam
        // fisicamente entre ~10/20/30 fps por exposição/driver; com PTS de wallclock o
        // filtro fps limita/duplica para o teto configurado e o mpdecimate remove a
        // redundância em seguida sem acelerar ou desacelerar o relógio da gravação.
        if (plan.NeedsFpsConversion || settings.AdaptiveRecordingEnabled)
            filters.Add($"fps={plan.OutputFps}");


        // Em cenas internas escuras, ruído do sensor pode parecer movimento em cada frame.
        // Uma redução temporal leve antes do mpdecimate estabiliza paredes/sombras e melhora
        // tanto a decisão de quadro redundante quanto a compressibilidade do HEVC.
        if (surveillanceMode)
            filters.Add("hqdn3d=1.5:1.5:4.5:4.5");




        if (settings.AdaptiveRecordingEnabled)
        {
            var maxFps = Math.Max(1, plan.OutputFps);
            var minFps = Math.Clamp(settings.AdaptiveMinFps, 1, maxFps);
            if (minFps < maxFps)
            {
                var maxDrops = Math.Max(1, (int)Math.Ceiling(maxFps / (double)minFps) - 1);
                var profile = (settings.AdaptiveMotionProfile ?? "balanced").Trim().ToLowerInvariant();
                // Calibração de campo 28/09/2026 (Fifine K420 / 1080p):
                // os thresholds padrão do mpdecimate tratavam ruído de sensor/exposição
                // como movimento e mantinham 20 FPS mesmo com o quarto vazio. Estes perfis
                // foram validados offline contra trechos reais estáticos e com movimento.
                // O maxDrops abaixo continua garantindo o piso AdaptiveMinFps configurado.
                var (hi, lo, frac) = profile switch
                {
                    // Preserva praticamente todo movimento; economiza principalmente em
                    // cenas claras e realmente estáticas.
                    "conservative" => (64 * 18, 64 * 8, 0.45),

                    // Perfil padrão: movimento amplo permanece próximo do teto; pequenas
                    // movimentações continuam fluidas, enquanto cenas estáticas convergem
                    // para o piso sempre que o ruído da câmera permite.
                    "economy" => (64 * 96, 64 * 32, 0.70),
                    _ => (64 * 64, 64 * 24, 0.65)
                };
                filters.Add(
                    $"mpdecimate=max={maxDrops}:hi={hi}:lo={lo}:frac={frac.ToString("0.00", CultureInfo.InvariantCulture)}");
            }
        }




        if (settings.TimestampOverlay)
        {
            // O relógio vem DEPOIS do mpdecimate. Se viesse antes, a mudança dos
            // segundos seria interpretada como movimento e impediria a economia.
            filters.Add("drawtext=" +
                        "fontfile='C\\:/Windows/Fonts/arial.ttf':" +
                        "text='%{localtime}':" +
                        "x=18:y=18:" +
                        "fontsize=max(20\\,h/34):" +
                        "fontcolor=white:" +
                        "box=1:boxcolor=black@0.60:boxborderw=8");
        }




        return string.Join(',', filters);
    }




}