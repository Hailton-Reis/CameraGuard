using CameraGuard.App.Diagnostics;
using CameraGuard.App.Safety;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Catalog;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Infrastructure.Diagnostics;
using CameraGuard.Infrastructure.Maintenance;
using CameraGuard.Infrastructure.Power;
using CameraGuard.Infrastructure.Protection;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Infrastructure.Updates;
using CameraGuard.Recording;
using CameraGuard.Recording.Catalog;
using CameraGuard.Recording.Devices;
using CameraGuard.Recording.FFmpeg;
using CameraGuard.Recording.Recovery;
using CameraGuard.Recording.Timeline;


namespace CameraGuard.App;


internal static class Program
{
    internal static UpdateChannelService CreateUpdateService(
        string root, JsonLineAppLogger logger, System.Net.Http.HttpMessageHandler? handler = null)
        => new(root, System.Windows.Forms.Application.ProductVersion, "RC8.1", logger, handler);

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--check-installed-package"])
        {
            Environment.ExitCode = InstalledPackageCheck.Run();
            return;
        }
        if (args is ["--capture-installed-layout", var outputDirectory])
        {
            Environment.ExitCode = InstalledPackageCheck.CaptureWorkspaceWindows(outputDirectory);
            return;
        }
        if (args is ["--check-installed-recording-stop"])
        {
            Environment.ExitCode = InstalledPackageCheck.CheckRecordingStopAsync().GetAwaiter().GetResult();
            return;
        }
        if (args is ["--check-installed-update-staging"])
        {
            Environment.ExitCode = InstalledPackageCheck.CheckUpdateStagingAsync().GetAwaiter().GetResult();
            return;
        }
        if (args is ["--check-installed-google-client"])
        {
            try { Environment.ExitCode = GoogleDriveDirectArchive.HasBundledClient ? 0 : 78; }
            catch (InvalidDataException) { Environment.ExitCode = 79; }
            catch (System.Text.Json.JsonException) { Environment.ExitCode = 79; }
            return;
        }
        if (args is ["--check-installed-playback", var fixtureDirectory])
        {
            Environment.ExitCode = InstalledPackageCheck.CheckPlaybackAsync(fixtureDirectory).GetAwaiter().GetResult();
            return;
        }
        ApplicationConfiguration.Initialize();
        using var single = new SingleInstanceGuard(relaunchGracePeriod: TimeSpan.FromSeconds(5));
        if (!single.IsPrimaryInstance)
        {
            MessageBox.Show(
                "O CameraGuard ainda está aberto ou finalizando. Aguarde alguns segundos e tente novamente.",
                "CameraGuard",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }


        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CameraGuard");
        Directory.CreateDirectory(appData);
        var testRuntime = TryResolveProjectDriveTestRuntime(appData);
        var runtimeArtifactsRoot = testRuntime?.ArtifactsRootDirectory ?? appData;
        Directory.CreateDirectory(runtimeArtifactsRoot);
        var configPath = Path.Combine(appData, "config.json");
        var settingsStore = new SettingsStore(configPath);
        var settingsLoad = settingsStore.LoadWithRecoveryAsync().GetAwaiter().GetResult();
        var settings = settingsLoad.Settings;
        using var runtimeFaults = new RuntimeFaultMonitor(runtimeArtifactsRoot, settings.Storage);
        runtimeFaults.Start();
        var rootWasMissing = string.IsNullOrWhiteSpace(settings.Storage.RootDirectory);
        var rootWasNormalized = false;


        // R015.21: versões R015.17/R015.18 podiam persistir "...\\CameraGuard\\Gravacoes"
        // como a pasta BASE, enquanto StorageLayout adiciona a subpasta "Gravacoes".
        // Normalize somente esse padrão gerado pelo próprio CameraGuard para evitar
        // "...\\Gravacoes\\Gravacoes" sem reinterpretar pastas escolhidas livremente.
        if (!rootWasMissing && settings.ConfigVersion <= 12)
        {
            var normalizedRoot = NormalizeLegacyRecordingRoot(settings.Storage.RootDirectory);
            if (!string.Equals(normalizedRoot, settings.Storage.RootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                settings.Storage.RootDirectory = normalizedRoot;
                rootWasNormalized = true;
            }
        }


        // No primeiro uso, a tela inicial é a dona da escolha/criação da pasta base.
        if (rootWasMissing && settings.Application.FirstRunCompleted)
            settings.Storage.RootDirectory = GetDefaultRecordingRoot();


        var executablePath = Environment.ProcessPath ?? Application.ExecutablePath;
        var startup = new StartupRegistrationService();
        if (!settings.Application.FirstRunCompleted)
        {
            using var firstRun = new FirstRunForm(settings, settingsStore, startup, executablePath);
            if (firstRun.ShowDialog() != DialogResult.OK) return;
        }
        else if (rootWasMissing || rootWasNormalized || !File.Exists(configPath))
        {
            // Migração defensiva: configurações antigas podem não ter pasta raiz persistida
            // ou podem carregar o padrão legado "...\\CameraGuard\\Gravacoes".
            settingsStore.SaveAsync(settings).GetAwaiter().GetResult();
        }


        var schemaPath = Path.Combine(AppContext.BaseDirectory, "schema_R008.sql");
        var ffmpegPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        var databasePath = Path.Combine(appData, "catalog.db");
        var effectiveStorageRoot = testRuntime?.LocalSpoolRootDirectory ?? settings.Storage.RootDirectory;
        var archiveRootOverride = testRuntime?.ArchiveRootDirectory;
        var diagnosticsDirectory = Path.Combine(runtimeArtifactsRoot, "Diagnosticos");
        using var logger = new JsonLineAppLogger(Path.Combine(runtimeArtifactsRoot, "Logs"));

        if (testRuntime is not null)
        {
            Directory.CreateDirectory(effectiveStorageRoot);
            Directory.CreateDirectory(diagnosticsDirectory);
            Directory.CreateDirectory(Path.Combine(runtimeArtifactsRoot, "Logs"));
            Directory.CreateDirectory(Path.Combine(runtimeArtifactsRoot, "Support"));
            try
            {
                File.WriteAllText(
                    Path.Combine(runtimeArtifactsRoot, "MODO_TESTE_DRIVE_ATIVO.txt"),
                    "CameraGuard R016.13 — modo de teste: captura no buffer local e arquivamento contínuo no Google Drive do projeto. " +
                    "Diagnósticos/logs continuam no Drive para análise. A configuração definitiva do usuário não foi alterada. " +
                    "Remova 03_CONTROLE_DO_PROJETO\\TEST_MODE_DRIVE.flag ou execute a versão instalada fora da árvore do projeto para voltar ao comportamento normal.");
            }
            catch { }
        }


        // R016.7: qualquer mudança da pasta base é processada antes de StorageLayout,
        // catálogo, recovery e recorder existirem. Assim nenhum serviço fica apontando
        // para uma raiz antiga durante a mesma execução.
        var storageRootMigration = new StorageRootMigrationService(appData, databasePath, diagnosticsDirectory, logger);
        try
        {
            var storageMigrationResult = storageRootMigration.ProcessPendingAsync(settings, settingsStore).GetAwaiter().GetResult();
            if (storageMigrationResult is { Status: not "PASS" })
            {
                MessageBox.Show(
                    "A mudança da pasta base não pôde ser concluída. A pasta anterior foi preservada. " +
                    "Consulte o diagnóstico storage-root-migration-latest.json para detalhes.",
                    "CameraGuard — armazenamento",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            logger.ErrorAsync("storage.root.migration.startup.failed", "Falha inesperada ao processar migração da pasta base.", ex).GetAwaiter().GetResult();
            MessageBox.Show(
                $"A mudança da pasta base falhou e a configuração anterior será mantida.\n\n{ex.Message}",
                "CameraGuard — armazenamento",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }


        try
        {
            EnsureWritableBaseDirectory(effectiveStorageRoot);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Não foi possível preparar a pasta de gravações:\n{effectiveStorageRoot}\n\n{ex.Message}",
                "CameraGuard",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }


        var storage = new StorageLayout(effectiveStorageRoot);
        var catalog = new SqliteCatalogRepository(databasePath);
        catalog.InitializeAsync(File.ReadAllText(schemaPath)).GetAwaiter().GetResult();
        var recoveryCatalog = new CatalogRecoveryRepository(databasePath);


        var catalogMigrations = new CatalogMigrationService(
            databasePath,
            Path.Combine(runtimeArtifactsRoot, "CatalogBackups"),
            diagnosticsDirectory,
            logger);
        try
        {
            catalogMigrations.ApplyPendingAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Não foi possível validar/atualizar o catálogo do CameraGuard.\n\n{ex.Message}\n\nA gravação não será iniciada para evitar risco aos dados.",
                "CameraGuard — catálogo",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }
        using var power = new PowerManager();
        var disk = new DiskPressureService();
        var manifestRepair = new DailyManifestRepairService(catalog, storage);
        var fragmentSync = new FragmentCatalogSynchronizer(catalog, storage);
        var discovery = new FfmpegDeviceDiscovery(ffmpegPath);
        var capabilities = new DeviceCapabilitiesProbe(ffmpegPath);
        var encoderSelector = new EncoderSelector(ffmpegPath);
        try
        {
            if (testRuntime is null)
                startup.Apply(settings.Application.StartWithWindows, executablePath);
            else
                startup.RemoveIfMatches(executablePath);
        }
        catch (Exception ex) { logger.WarningAsync("startup.registration.failed", "Não foi possível sincronizar a inicialização com o Windows.", new { ex.Message }).GetAwaiter().GetResult(); }


        // Recupera sessões interrompidas antes de permitir nova gravação.
        var bootRecovery = new BootRecoveryService(recoveryCatalog, fragmentSync, manifestRepair, storage, logger);
        try { bootRecovery.RunAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { logger.ErrorAsync("boot.recovery.failed", "Falha na recuperação de boot.", ex).GetAwaiter().GetResult(); }


        var selection = new DeviceSelectionService();
        var backup = new DailyBackupService(storage, settings.Storage, logger);
        var cloudArchive = new CloudArchiveService(storage, settings.Storage, logger, archiveRootOverride);
        bool CanDeleteDay(string dayKey) => cloudArchive.CanDeleteDay(dayKey) && backup.CanDeleteDay(dayKey);
        var retention = new RetentionService(catalog, disk, manifestRepair, storage, CanDeleteDay);
        var runner = new FfmpegProcessRunner(ffmpegPath);
        var recorder = new RecorderCoordinator(
            settings,
            discovery,
            selection,
            capabilities,
            encoderSelector,
            runner,
            storage,
            disk,
            retention,
            power,
            new RecorderCatalogBridge(catalog),
            fragmentSync,
            manifestRepair,
            new DayRolloverService(),
            logger);


        var epochGc = new EpochGarbageCollector(recoveryCatalog, storage, manifestRepair, logger);
        var maintenance = new MaintenanceService(retention, epochGc, settings, logger, backup);
        var protection = new ProtectedRangeService(catalog, () => settings.Storage.ProtectLastClassMinutes);
        var diagnostics = new DiagnosticsService(settings, storage, disk, runner, encoderSelector, () => recorder.Status, cloudArchive);
        var preflight = new PreflightService(ffmpegPath, schemaPath, settings, storage, disk, discovery, selection, capabilities, encoderSelector, logger);
        var library = new RecordingLibraryService(effectiveStorageRoot, ffmpegPath, settings.Storage, cloudArchive.ArchiveRootDirectory);
        var support = new SupportBundleService(runtimeArtifactsRoot, settings);
        using var updates = CreateUpdateService(runtimeArtifactsRoot, logger);
        var moduleHealth = new ModuleHealthService(
            settings,
            storage,
            disk,
            ffmpegPath,
            schemaPath,
            databasePath,
            diagnosticsDirectory,
            library,
            logger);


        Func<SettingsView> settingsViewFactory = () => new SettingsView(
            settings,
            settingsStore,
            discovery,
            startup,
            executablePath,
            () => MainForm.IsRecordingLike(recorder.Status.State),
            storageRootMigration,
            testRuntime?.LocalSpoolRootDirectory,
            testRuntime?.ArchiveRootDirectory);


        Func<Form> historyFactory = () => new HistoryForm(library);
        var form = new MainForm(recorder, protection, diagnostics, preflight, diagnosticsDirectory, settingsViewFactory, historyFactory, library, support, updates);
        var context = new CameraGuardApplicationContext(form, recorder, settings.Application.StartMinimized);
        var batterySafety = new BatterySafetyService(settings, recorder, logger);
        batterySafety.RecordingStoppedForLowBattery += percent =>
        {
            context.ShowWarning("CameraGuard — bateria baixa", $"Bateria em {percent}%. A gravação foi finalizada com segurança.");
            form.ShowLowBatteryNotice(percent);
        };
        batterySafety.Start();


        if (settingsLoad.Recovered)
            context.ShowWarning("CameraGuard — configuração recuperada", settingsLoad.RecoveryMessage ?? "A configuração foi recuperada automaticamente.");


        // Serviços de housekeeping não competem com boot/recovery/autostart. A reserva
        // mínima de disco continua sendo validada pelo RecorderCoordinator antes de gravar.
        cloudArchive.Start(initialDelay: TimeSpan.FromSeconds(2));
        maintenance.Start(initialDelay: TimeSpan.FromMinutes(5));
        moduleHealth.Start(initialDelay: TimeSpan.FromMinutes(2));
        if (testRuntime is null && settings.Application.AutoStartRecording)
        {
            try { recorder.StartAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { logger.ErrorAsync("autostart.failed", "Falha no início automático.", ex).GetAwaiter().GetResult(); }
        }


        try { Application.Run(context); }
        finally
        {
            // R015.23: o message loop já terminou aqui. Nunca espere indefinidamente
            // por um serviço async que possa ter capturado contexto ou travado em driver/I/O.
            // Cada cleanup roda fora do contexto WinForms e possui limite próprio; se um
            // serviço exceder o limite, o processo continua encerrando e o boot recovery
            // preserva a segurança de eventual sessão incompleta.
            DisposeAsyncBounded(moduleHealth, "module-health", TimeSpan.FromSeconds(3), runtimeArtifactsRoot);
            DisposeAsyncBounded(batterySafety, "battery", TimeSpan.FromSeconds(4), runtimeArtifactsRoot);
            DisposeAsyncBounded(maintenance, "maintenance", TimeSpan.FromSeconds(5), runtimeArtifactsRoot);
            DisposeAsyncBounded(recorder, "recorder", TimeSpan.FromSeconds(10), runtimeArtifactsRoot);
            try { cloudArchive.RunOnceAsync().GetAwaiter().GetResult(); } catch { }
            DisposeAsyncBounded(cloudArchive, "cloud-archive", TimeSpan.FromSeconds(8), runtimeArtifactsRoot);
        }
    }


    private sealed record ProjectDriveTestRuntime(
        string LocalSpoolRootDirectory,
        string ArchiveRootDirectory,
        string ArtifactsRootDirectory);


    private static ProjectDriveTestRuntime? TryResolveProjectDriveTestRuntime(string appData)
    {
        try
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            DirectoryInfo? solutionRoot = null;
            for (var depth = 0; current is not null && depth < 8; depth++, current = current.Parent)
            {
                if (current.Name.Equals("SOLUCAO_ATUAL", StringComparison.OrdinalIgnoreCase))
                {
                    solutionRoot = current;
                    break;
                }
            }

            if (solutionRoot?.Parent?.Parent is not DirectoryInfo projectRoot)
                return null;

            var controlDirectory = Path.Combine(projectRoot.FullName, "03_CONTROLE_DO_PROJETO");
            var flagPath = Path.Combine(controlDirectory, "TEST_MODE_DRIVE.flag");
            if (!File.Exists(flagPath))
                return null;

            // Modo de ensaio: captura sempre local; somente arquivos fechados são
            // entregues ao Drive. Isso evita que o provedor de sync participe do
            // caminho crítico do FFmpeg.
            var archiveRoot = Path.Combine(controlDirectory, "TESTES_RUNTIME", "R016.13");
            var localSpool = Path.Combine(appData, "Spool", "R016.13");
            Directory.CreateDirectory(archiveRoot);
            Directory.CreateDirectory(localSpool);
            return new ProjectDriveTestRuntime(localSpool, archiveRoot, archiveRoot);
        }
        catch
        {
            // O modo de teste é opt-in e best-effort. Qualquer falha mantém o comportamento
            // definitivo/local sem impedir o CameraGuard de iniciar.
            return null;
        }
    }


    private static void DisposeAsyncBounded(IAsyncDisposable disposable, string component, TimeSpan timeout, string appData)
    {
        try
        {
            var cleanup = Task.Run(async () => await disposable.DisposeAsync().ConfigureAwait(false));
            if (cleanup.Wait(timeout))
            {
                // Observa eventual exceção sem permitir que ela impeça a saída.
                try { cleanup.GetAwaiter().GetResult(); } catch { }
                return;
            }


            WriteShutdownFallback(appData, component, $"cleanup excedeu {timeout.TotalSeconds:0}s; saída continuará");
        }
        catch (Exception ex)
        {
            WriteShutdownFallback(appData, component, $"cleanup falhou: {ex.GetType().Name}: {ex.Message}");
        }
    }


    private static void WriteShutdownFallback(string appData, string component, string message)
    {
        try
        {
            var directory = Path.Combine(appData, "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "shutdown-fallback.log"),
                $"{DateTimeOffset.UtcNow:O} [{component}] {message}{Environment.NewLine}");
        }
        catch
        {
            // A proteção contra travamento não pode depender do próprio logger.
        }
    }


    private static string GetDefaultRecordingRoot()
    {
        var videos = Environment.GetFolderPath(
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolderOption.Create);


        if (!string.IsNullOrWhiteSpace(videos))
            return Path.Combine(videos, "CameraGuard");


        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            return Path.Combine(profile, "CameraGuard");


        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CameraGuard",
            "Media");
    }


    private static string NormalizeLegacyRecordingRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return root;


        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var leaf = Path.GetFileName(full);
            var parent = Directory.GetParent(full);


            if (leaf.Equals("Gravacoes", StringComparison.OrdinalIgnoreCase) &&
                parent is not null &&
                parent.Name.Equals("CameraGuard", StringComparison.OrdinalIgnoreCase))
            {
                // Se uma versão anterior já gravou usando essa pasta como BASE, os arquivos
                // podem estar em CameraGuard\Gravacoes\Gravacoes. Não mude a raiz
                // automaticamente nesse caso: preservar acesso aos dados é mais importante
                // que corrigir a estética do caminho. Uma migração explícita será necessária.
                var nestedRecordingDirectory = Path.Combine(full, "Gravacoes");
                var nestedHasData = Directory.Exists(nestedRecordingDirectory) &&
                                    Directory.EnumerateFileSystemEntries(nestedRecordingDirectory).Any();
                if (!nestedHasData)
                    return parent.FullName;
            }


            return full;
        }
        catch
        {
            return root;
        }
    }


    private static void EnsureWritableBaseDirectory(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("A pasta base do CameraGuard não foi definida.");


        var full = Path.GetFullPath(root);
        Directory.CreateDirectory(full);
        var probe = Path.Combine(full, $".cameraguard-write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write("CameraGuard write test");
        }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
        }
    }


}