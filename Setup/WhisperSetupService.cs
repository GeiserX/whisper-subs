using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace WhisperSubs.Setup
{
    public class WhisperSetupService
    {
        private readonly ILogger _logger;
        private readonly string _dataPath;

        // Shared HttpClient — reused across all requests to avoid socket exhaustion.
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        // Static progress tracking — polled by the API endpoint.
        private static string _currentOperation = "";
        private static double _progress;
        private static string _progressMessage = "";
        private static bool _isRunning;
        private static string? _error;
        private static readonly object _lock = new();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("WhisperSubs-Jellyfin-Plugin");
            return client;
        }

        public static DownloadProgress CurrentProgress
        {
            get
            {
                lock (_lock)
                {
                    return new DownloadProgress
                    {
                        Operation = _currentOperation,
                        Percent = _progress,
                        Message = _progressMessage,
                        IsRunning = _isRunning,
                        Error = _error
                    };
                }
            }
        }

        /// <summary>
        /// Atomically acquires the download lock. Returns false if a download is already running.
        /// Must be called (and succeed) before invoking DownloadModelAsync / DownloadBinaryAsync.
        /// </summary>
        public static bool TryAcquire(string operation, string initialMessage)
        {
            lock (_lock)
            {
                if (_isRunning) return false;
                _isRunning = true;
                _error = null;
                _currentOperation = operation;
                _progress = 0;
                _progressMessage = initialMessage;
                return true;
            }
        }

        public WhisperSetupService(ILogger logger, string dataPath)
        {
            _logger = logger;
            _dataPath = dataPath;
        }

        public string WhisperDirectory => Path.Combine(_dataPath, "whisper");
        public string ModelsDirectory => Path.Combine(_dataPath, "whisper", "models");

        // Silero VAD model lives in its own subdir so it never collides with the
        // transcription-model selection logic (which picks the largest .bin in ModelsDirectory).
        public string VadDirectory => Path.Combine(_dataPath, "whisper", "vad");
        public string VadModelPath => Path.Combine(VadDirectory, ModelCatalog.VadModelFileName);

        /// <summary>Default on-disk location for a specific VAD model file inside the managed vad/ dir. (Issue #105.)</summary>
        public string VadModelPathFor(string fileName) => Path.Combine(VadDirectory, fileName);

        /// <summary>
        /// True when <paramref name="path"/> lives directly in the managed vad/ directory — i.e. it is
        /// one of the plugin's own downloaded models (or the legacy auto-written path), not a genuine
        /// external custom model a user pointed at. Lets the resolver honour a real external override
        /// while ignoring a stale auto-written path when the user switches versions. Pure (string-only)
        /// so it is unit-testable. (Issue #105.)
        /// </summary>
        internal static bool IsManagedVadPath(string? path, string vadDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(path));
                return parent != null
                    && string.Equals(parent, Path.GetFullPath(vadDirectory), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // Dedicated language-detection model lives in its own subdir so it never collides with the
        // transcription-model selection logic (which picks the largest .bin in ModelsDirectory).
        public string DetectDirectory => Path.Combine(_dataPath, "whisper", "detect");
        public string DetectionModelPath => Path.Combine(DetectDirectory, ModelCatalog.DetectionModelFileName);

        public string BinaryPath => Path.Combine(WhisperDirectory,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "whisper-cli.exe" : "whisper-cli");

        public static string GetPlatformIdentifier()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return RuntimeInformation.OSArchitecture == Architecture.X64 ? "win-x64" : "win-x86";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        }

        /// <summary>
        /// Checks whether the auto-downloaded binary and model exist.
        /// Also checks if the current config already points to valid files.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Requires Plugin.Instance (Jellyfin runtime)")]
        public SetupStatus GetStatus()
        {
            var config = Plugin.Instance.Configuration;
            var autoBinaryExists = File.Exists(BinaryPath);
            var configBinaryValid = !string.IsNullOrEmpty(config.WhisperBinaryPath)
                                    && File.Exists(config.WhisperBinaryPath);

            // Check for any model in the auto-download directory (largest first for determinism)
            string? autoModelPath = null;
            if (Directory.Exists(ModelsDirectory))
            {
                var bins = Directory.GetFiles(ModelsDirectory, "*.bin")
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .ToArray();
                if (bins.Length > 0) autoModelPath = bins[0];
            }

            var configModelValid = !string.IsNullOrEmpty(config.WhisperModelPath)
                                   && File.Exists(config.WhisperModelPath);

            // Also check if whisper-cli is discoverable in PATH
            var inPath = IsWhisperInPath();

            var binaryOk = autoBinaryExists || configBinaryValid || inPath;
            var modelOk = autoModelPath != null || configModelValid;

            // "The file is there" is not "it runs". A CUDA build survives the container it was downloaded
            // in being recreated without the NVIDIA runtime, and then exits 127 on every job while this
            // page still says ready. Probe the binary that would actually run — cached, so polling this
            // endpoint does not spawn a process each time. (Issue #185.)
            var launchError = binaryOk
                ? LocalBinaryHealth.Instance.Check(ProbeInstalledBinaryLaunch)
                : null;

            // Only the auto-downloaded binary can be attributed to a release. A manual path or a
            // PATH binary is the admin's to manage, and an empty recorded version means the download
            // predates this tracking, so neither is flagged. A download also sets the configured path, so
            // compare the paths instead of asking whether one is configured.
            var binaryPath = configBinaryValid ? config.WhisperBinaryPath
                           : autoBinaryExists ? BinaryPath
                           : null;
            var isAutoDownloaded = BinaryFallback.IsDownloaded(binaryPath, BinaryPath);
            var pluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? string.Empty;
            var binaryFromOlderRelease = IsBinaryFromOlderRelease(
                isAutoDownloaded: isAutoDownloaded,
                installedVersion: config.WhisperBinaryVersion,
                runningVersion: pluginVersion);

            return new SetupStatus
            {
                BinaryFound = binaryOk,
                BinaryFoundInPath = inPath && !autoBinaryExists && !configBinaryValid,
                BinaryPath = binaryPath ?? (inPath ? "whisper-cli (PATH)" : null),
                ModelFound = modelOk,
                ModelPath = configModelValid ? config.WhisperModelPath : autoModelPath,
                Platform = GetPlatformIdentifier(),
                SetupComplete = IsSetupComplete(binaryOk, modelOk, launchError),
                BinaryLaunchError = launchError,
                InstalledVariant = config.WhisperBinaryVariant,
                InstalledVariantName = BinaryFallback.InstalledName(
                    BinaryCatalog.Variants, config.WhisperBinaryVariant, binaryPath, BinaryPath),
                FallbackNote = isAutoDownloaded ? config.WhisperBinaryFallbackNote : "",
                InstalledBinaryVersion = config.WhisperBinaryVersion,
                PluginVersion = pluginVersion,
                BinaryFromOlderRelease = binaryFromOlderRelease,
                Gpu = DetectGpu()
            };
        }

        /// <summary>
        /// Whether setup is complete: a binary and a model are present AND the binary actually starts. Pure
        /// so the third term is pinned by a test — "the file is on disk" standing in for "the binary runs" is
        /// precisely the defect in issue #185, where the page reported ready while every job exited 127.
        /// </summary>
        internal static bool IsSetupComplete(bool binaryOk, bool modelOk, string? binaryLaunchError)
            => binaryOk && modelOk && string.IsNullOrEmpty(binaryLaunchError);

        /// <summary>
        /// Downloads a whisper model from HuggingFace and saves it to the models directory.
        /// After download, automatically updates the plugin configuration.
        /// </summary>
        /// <summary>
        /// Downloads a whisper model. Caller must call TryAcquire("model", ...) first.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "HTTP download + Plugin.Instance")]
        public async Task DownloadModelAsync(string modelFileName, CancellationToken cancellationToken)
        {
            try
            {
                Directory.CreateDirectory(ModelsDirectory);

                var url = $"{ModelCatalog.HuggingFaceBaseUrl}/{modelFileName}";
                var destPath = Path.Combine(ModelsDirectory, modelFileName);
                var tempPath = destPath + ".downloading";

                _logger.LogInformation("Downloading model {Model} from {Url}", modelFileName, url);

                using var response = await SharedHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1;

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);

                var buffer = new byte[81920];
                long downloaded = 0;
                int bytesRead;

                while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    downloaded += bytesRead;

                    if (totalBytes > 0)
                    {
                        var pct = (double)downloaded / totalBytes * 100;
                        var dlMB = downloaded / (1024.0 * 1024.0);
                        var totMB = totalBytes / (1024.0 * 1024.0);
                        lock (_lock)
                        {
                            _progress = pct;
                            _progressMessage = $"Downloading {modelFileName}: {dlMB:F1} / {totMB:F1} MB ({pct:F1}%)";
                        }
                    }
                }

                // Close the file stream before moving
                await fileStream.FlushAsync(cancellationToken);
                fileStream.Close();

                // Reject truncated downloads
                if (totalBytes > 0 && downloaded != totalBytes)
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    throw new InvalidOperationException(
                        $"Download incomplete: received {downloaded} of {totalBytes} bytes.");
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);

                // Verify downloaded file size against catalog
                var catalogEntry = ModelCatalog.Models.FirstOrDefault(m =>
                    string.Equals(m.FileName, modelFileName, StringComparison.OrdinalIgnoreCase));
                if (catalogEntry != null)
                {
                    var actualSizeMB = new FileInfo(destPath).Length / (1024.0 * 1024.0);
                    if (actualSizeMB < catalogEntry.SizeMB * 0.9)
                    {
                        File.Delete(destPath);
                        throw new InvalidOperationException(
                            $"Downloaded file is {actualSizeMB:F0} MB but expected ~{catalogEntry.SizeMB} MB. " +
                            "The file may be corrupted or truncated.");
                    }
                    _logger.LogInformation("Model size verified: {Actual:F1} MB (expected ~{Expected} MB)",
                        actualSizeMB, catalogEntry.SizeMB);
                }

                // Compute and log SHA256 for audit
                var sha256 = ComputeSha256(destPath);
                _logger.LogInformation("Model {Model} SHA256: {Hash}", modelFileName, sha256);

                // Auto-apply to plugin config
                var config = Plugin.Instance.Configuration;
                config.WhisperModelPath = destPath;
                Plugin.Instance.SaveConfiguration();

                lock (_lock)
                {
                    _progress = 100;
                    _progressMessage = $"Model {modelFileName} downloaded successfully.";
                }

                _logger.LogInformation("Model downloaded to {Path} and config updated", destPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock)
                {
                    _error = ex.Message;
                    _progressMessage = $"Error downloading model: {ex.Message}";
                }
                _logger.LogError(ex, "Error downloading model {Model}", modelFileName);
                throw;
            }
            finally
            {
                lock (_lock) { _isRunning = false; }
            }
        }

        /// <summary>
        /// Downloads the Silero VAD ggml model used by whisper-cli's native --vad. Small (~865 KB).
        /// Caller must call TryAcquire("vad", ...) first. Sets config.VadModelPath on success.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "HTTP download + Plugin.Instance")]
        public async Task DownloadVadModelAsync(string? versionKey, CancellationToken cancellationToken)
        {
            var option = ModelCatalog.ResolveVadModel(versionKey);
            try
            {
                Directory.CreateDirectory(VadDirectory);

                var destPath = VadModelPathFor(option.FileName);
                var tempPath = destPath + ".downloading";

                _logger.LogInformation("Downloading Silero VAD model ({Key}) from {Url}", option.Key, option.Url);

                using var response = await SharedHttpClient.GetAsync(option.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1;

                await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        downloaded += bytesRead;
                        if (totalBytes > 0)
                        {
                            lock (_lock)
                            {
                                _progress = (double)downloaded / totalBytes * 100;
                                _progressMessage = $"Downloading Silero VAD model: {downloaded / 1024.0:F0} / {totalBytes / 1024.0:F0} KB";
                            }
                        }
                    }
                    await fileStream.FlushAsync(cancellationToken);
                }

                // Reject truncated downloads (the model is ~865 KB; allow 10% slack).
                var actualBytes = new FileInfo(tempPath).Length;
                if (actualBytes < option.SizeBytes * 0.9)
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    throw new InvalidOperationException(
                        $"Downloaded VAD model is {actualBytes} bytes but expected ~{option.SizeBytes}. File may be corrupted.");
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);

                var sha256 = ComputeSha256(destPath);
                _logger.LogInformation("VAD model SHA256: {Hash}", sha256);

                // Plugin.Instance can be transiently null during reload/teardown; the file is on
                // disk regardless and ResolveVadModelPath finds it at the default location, so a
                // missed config write self-recovers.
                var plugin = Plugin.Instance;
                if (plugin != null)
                {
                    plugin.Configuration.VadModelPath = destPath;
                    plugin.SaveConfiguration();
                }

                lock (_lock)
                {
                    _progress = 100;
                    _progressMessage = "Silero VAD model downloaded successfully.";
                }
                _logger.LogInformation("VAD model downloaded to {Path}", destPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock)
                {
                    _error = ex.Message;
                    _progressMessage = $"Error downloading VAD model: {ex.Message}";
                }
                _logger.LogError(ex, "Error downloading Silero VAD model");
                throw;
            }
            finally
            {
                lock (_lock) { _isRunning = false; }
            }
        }

        /// <summary>
        /// Resolves the Silero VAD model path with a 3-tier priority: (1) a genuine external override —
        /// a non-managed <paramref name="configuredPath"/> that exists — wins; (2) the selected version's
        /// model at its managed <c>vad/</c> location, so switching <paramref name="versionKey"/> takes
        /// effect even when a stale managed path is still recorded in config; (3) any existing
        /// <paramref name="configuredPath"/> as a fallback while the newly selected version downloads.
        /// Returns null when nothing is present yet. (Issue #105.)
        /// </summary>
        public string? ResolveVadModelPath(string? configuredPath, string? versionKey = null)
        {
            // 1. A genuine external override — a custom model file the user pointed at, living OUTSIDE
            //    the managed vad/ dir — always wins.
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)
                && !IsManagedVadPath(configuredPath, VadDirectory))
                return configuredPath;

            // 2. The selected version's model at its default location. A legacy install's auto-written
            //    configuredPath points inside vad/, so it is ignored here in favour of the version the
            //    user actually selected — switching versions in the UI then takes effect. (Issue #105.)
            var selectedPath = VadModelPathFor(ModelCatalog.ResolveVadModel(versionKey).FileName);
            if (File.Exists(selectedPath)) return selectedPath;

            // 3. Last resort: any configured path that still exists (e.g. a previously downloaded
            //    version recorded in config, present while the newly selected one is still downloading).
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                return configuredPath;

            return null;
        }

        /// <summary>
        /// Downloads the small dedicated language-detection model (ggml-base.bin, ~148 MB) used for
        /// the forced-subtitle per-chunk --detect-language calls. Stored in detect/ and resolved by
        /// file existence — it never touches config.WhisperModelPath, so the user's transcription
        /// model is left untouched. Caller must call TryAcquire("detect", ...) first. (Issue #95.)
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "HTTP download")]
        public async Task DownloadDetectionModelAsync(CancellationToken cancellationToken)
        {
            try
            {
                Directory.CreateDirectory(DetectDirectory);

                var destPath = DetectionModelPath;
                var tempPath = destPath + ".downloading";

                _logger.LogInformation("Downloading language-detection model from {Url}", ModelCatalog.DetectionModelUrl);

                using var response = await SharedHttpClient.GetAsync(ModelCatalog.DetectionModelUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1;

                await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        downloaded += bytesRead;
                        if (totalBytes > 0)
                        {
                            lock (_lock)
                            {
                                _progress = (double)downloaded / totalBytes * 100;
                                _progressMessage = $"Downloading language-detection model: {downloaded / (1024.0 * 1024.0):F1} / {totalBytes / (1024.0 * 1024.0):F1} MB";
                            }
                        }
                    }
                    await fileStream.FlushAsync(cancellationToken);
                }

                // Reject truncated downloads (allow 10% slack).
                var actualBytes = new FileInfo(tempPath).Length;
                if (actualBytes < ModelCatalog.DetectionModelSizeBytes * 0.9)
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    throw new InvalidOperationException(
                        $"Downloaded detection model is {actualBytes} bytes but expected ~{ModelCatalog.DetectionModelSizeBytes}. File may be corrupted.");
                }

                if (File.Exists(destPath)) File.Delete(destPath);
                File.Move(tempPath, destPath);

                var sha256 = ComputeSha256(destPath);
                _logger.LogInformation("Detection model SHA256: {Hash}", sha256);

                lock (_lock)
                {
                    _progress = 100;
                    _progressMessage = "Language-detection model downloaded successfully.";
                }
                _logger.LogInformation("Detection model downloaded to {Path}", destPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock)
                {
                    _error = ex.Message;
                    _progressMessage = $"Error downloading detection model: {ex.Message}";
                }
                _logger.LogError(ex, "Error downloading language-detection model");
                throw;
            }
            finally
            {
                lock (_lock) { _isRunning = false; }
            }
        }

        /// <summary>
        /// Detects which GPU backends are likely available on the host.
        /// </summary>
        public static GpuInfo DetectGpu()
        {
            var info = new GpuInfo();

            // NVIDIA: check for /dev/nvidia0 or nvidia-smi
            if (File.Exists("/dev/nvidia0") || File.Exists("/dev/nvidiactl"))
            {
                info.HasNvidia = true;
            }
            else
            {
                try
                {
                    var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "nvidia-smi", RedirectStandardOutput = true,
                        RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                    });
                    if (p != null) { p.WaitForExit(3000); info.HasNvidia = p.ExitCode == 0; }
                }
                catch { /* not available */ }
            }

            // CUDA userspace libraries — containers often have the GPU device passed
            // through but lack the CUDA runtime libraries.
            var cudaPaths = new[]
            {
                "/usr/local/cuda/lib64/libcudart.so",
                "/usr/lib/x86_64-linux-gnu/libcuda.so.1",
                "/usr/lib64/libcuda.so.1",
                "/usr/lib/libcuda.so.1"
            };
            info.HasCudaLibrary = Array.Exists(cudaPaths, File.Exists);

            // AMD ROCm: check for /dev/kfd (ROCm kernel driver)
            if (File.Exists("/dev/kfd"))
            {
                info.HasAmdGpu = true;
            }
            else
            {
                try
                {
                    var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "rocm-smi", RedirectStandardOutput = true,
                        RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
                    });
                    if (p != null) { p.WaitForExit(3000); info.HasAmdGpu = p.ExitCode == 0; }
                }
                catch { /* not available */ }
            }

            // ROCm userspace library
            var rocmPaths = new[]
            {
                "/opt/rocm/lib/libamdhip64.so",
                "/usr/lib/x86_64-linux-gnu/libamdhip64.so",
                "/usr/lib64/libamdhip64.so",
                "/usr/lib/libamdhip64.so"
            };
            info.HasRocmLibrary = Array.Exists(rocmPaths, File.Exists);

            // Intel / Vulkan: check for /dev/dri/renderD128
            if (File.Exists("/dev/dri/renderD128"))
            {
                info.HasRenderDevice = true;
            }

            // Vulkan userspace library — required at runtime by the vulkan binary.
            // The render device alone is not sufficient; containers often have /dev/dri
            // passed through but lack the libvulkan.so.1 userspace library.
            var vulkanPaths = new[]
            {
                "/lib/x86_64-linux-gnu/libvulkan.so.1",
                "/usr/lib/x86_64-linux-gnu/libvulkan.so.1",
                "/usr/lib/libvulkan.so.1",
                "/lib64/libvulkan.so.1",
                "/usr/lib64/libvulkan.so.1",
                "/lib/aarch64-linux-gnu/libvulkan.so.1"
            };
            info.HasVulkanLibrary = Array.Exists(vulkanPaths, File.Exists);

            // OpenMP runtime detection. The cpu/cuda12/vulkan/rocm binaries link libgomp for
            // performance; if it's missing the plugin auto-falls back to the self-contained
            // noavx build (compiled with -DGGML_OPENMP=OFF), so this is informational, not a blocker.
            var openmpPaths = new[]
            {
                "/lib/x86_64-linux-gnu/libgomp.so.1",
                "/usr/lib/x86_64-linux-gnu/libgomp.so.1",
                "/usr/lib/libgomp.so.1",
                "/lib64/libgomp.so.1",
                "/usr/lib64/libgomp.so.1",
                "/lib/aarch64-linux-gnu/libgomp.so.1"
            };
            info.HasOpenMP = Array.Exists(openmpPaths, File.Exists);

            // CPU AVX2 support. Our x64 cpu/cuda12/vulkan binaries are compiled with AVX2+FMA+F16C;
            // on a CPU that lacks those instructions they crash with SIGILL (illegal instruction,
            // exit 132). Only the *-noavx builds (SSE4.2) are safe there. ARM has no AVX concept,
            // and its binaries are built without it, so treat ARM as "AVX2 not required". The
            // GpuInfo.HasAvx property name is the JSON/UI contract (read by Web/configPage.html);
            // it semantically means "the AVX2-class instructions the prebuilt binaries require are
            // present" (true also on ARM, where those builds are safe to run).
            info.HasAvx = RuntimeInformation.OSArchitecture == Architecture.Arm64
                || DetectCpuHasAvx2();

            // Recommend variant based on detection — require both device AND userspace library.
            // GPU binaries are also AVX2-compiled, so a CPU without AVX2 must use a *-noavx variant.
            if (info.HasNvidia && info.HasCudaLibrary) info.RecommendedVariant = info.HasAvx ? "cuda12" : "cuda12-noavx";
            else if (info.HasAmdGpu && info.HasRocmLibrary) info.RecommendedVariant = "rocm";
            else if (info.HasRenderDevice && info.HasVulkanLibrary) info.RecommendedVariant = info.HasAvx ? "vulkan" : "vulkan-noavx";
            else info.RecommendedVariant = info.HasAvx ? "cpu" : "noavx";

            return info;
        }

        /// <summary>
        /// Downloads the whisper-cli binary from the whisper-subs GitHub release matching the
        /// current plugin version, validates it can launch, and on failure walks the
        /// <see cref="GetFallbackVariant"/> chain to a more-compatible build. Caller must call
        /// TryAcquire("binary", ...) first; this method owns releasing that lock.
        /// </summary>
        /// <param name="variant">A binary variant id from <see cref="BinaryCatalog"/> (e.g. "cpu",
        /// "noavx", "cuda12", "cuda12-noavx", "vulkan", "vulkan-noavx", "rocm").</param>
        [ExcludeFromCodeCoverage(Justification = "HTTP download + Plugin.Instance + process validation")]
        public async Task DownloadBinaryAsync(string variant, CancellationToken cancellationToken)
        {
            try
            {
                var currentVariant = variant;
                BinaryProblem? originalError = null;

                // Iterative fallback walk (cuda12 -> cpu -> noavx, etc.). The chain is a finite DAG
                // converging on a variant with no fallback, so this loop always terminates.
                while (true)
                {
                    BinaryProblem? validationError;
                    try
                    {
                        validationError = await DownloadAndValidateVariantAsync(currentVariant, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && originalError != null)
                    {
                        // A *fallback* download itself failed (e.g. the asset 404s). Surface the
                        // ORIGINAL validation reason so the user sees why the primary was rejected,
                        // not just the secondary download error.
                        _logger.LogError(ex, "Fallback download '{Variant}' failed; surfacing original validation error", currentVariant);
                        lock (_lock)
                        {
                            _progress = 100;
                            _error = originalError.ToString();
                            _progressMessage = $"whisper-cli could not be validated; any previous download was kept: {originalError} " +
                                $"(fallback '{currentVariant}' also failed: {ex.Message})";
                        }
                        return;
                    }

                    if (validationError == null)
                    {
                        var fallbackNote = originalError == null
                            ? ""
                            : BinaryFallback.Note(BinaryCatalog.Variants, variant, originalError, currentVariant);
                        var config = Plugin.Instance.Configuration;
                        config.WhisperBinaryPath = BinaryPath;
                        // Persist the variant that actually validated (after any fallback walk) so the
                        // setup page can re-offer it instead of re-defaulting to the recommendation.
                        config.WhisperBinaryVariant = currentVariant;
                        config.WhisperBinaryFallbackNote = fallbackNote;
                        // Record the release this came from. The URL is version-pinned, so without this
                        // there is no way to tell a binary from a superseded release from a current one.
                        config.WhisperBinaryVersion =
                            typeof(Plugin).Assembly.GetName().Version?.ToString() ?? string.Empty;
                        Plugin.Instance.SaveConfiguration();

                        lock (_lock)
                        {
                            _progress = 100;
                            _progressMessage = fallbackNote.Length > 0 ? fallbackNote : "whisper-cli downloaded successfully.";
                        }

                        _logger.LogInformation("Binary downloaded to {Path} and config updated", BinaryPath);
                        return;
                    }

                    _logger.LogWarning("Binary validation warning: {Error}", validationError);
                    originalError ??= validationError;

                    var fallbackVariant = GetFallbackVariant(currentVariant);
                    if (fallbackVariant == null)
                    {
                        lock (_lock)
                        {
                            _progress = 100;
                            _progressMessage = $"whisper-cli could not be validated; any previous download was kept: {validationError}";
                            _error = validationError.ToString();
                        }
                        _logger.LogWarning("whisper-cli failed validation and was not installed: {Error}", validationError);
                        return;
                    }

                    _logger.LogInformation("Binary '{Variant}' failed validation — auto-downloading fallback ({Fallback})", currentVariant, fallbackVariant);
                    lock (_lock)
                    {
                        _progressMessage = $"'{currentVariant}' binary failed ({validationError}). Downloading {fallbackVariant} fallback...";
                        _error = null;
                    }
                    currentVariant = fallbackVariant;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock)
                {
                    _error = ex.Message;
                    _progressMessage = $"Error downloading binary: {ex.Message}";
                }
                _logger.LogError(ex, "Error downloading whisper-cli binary");
                throw;
            }
            finally
            {
                lock (_lock) { _isRunning = false; }
            }
        }

        /// <summary>
        /// Downloads and validates a single binary variant. Returns null if the binary launches
        /// successfully, or the problem if validation failed (e.g. missing shared library); the
        /// binary already installed is replaced only on success. Does NOT touch the <c>_isRunning</c>
        /// lock — the caller owns it.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "HTTP download + process validation")]
        private async Task<BinaryProblem?> DownloadAndValidateVariantAsync(string variant, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(WhisperDirectory);

            var platform = GetPlatformIdentifier();
            var version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "3.3.0.0";
            var assetName = BinaryCatalog.GetAssetName(platform, variant);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) assetName += ".exe";

            var url = $"https://github.com/GeiserX/whisper-subs/releases/download/v{version}/{assetName}";

            _logger.LogInformation("Downloading whisper-cli from {Url} for platform {Platform}", url, platform);

            using var response = await SharedHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1;
            var tempPath = BinaryPath + ".downloading";

            try
            {
                await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                {
                    var buffer = new byte[81920];
                    long downloaded = 0;
                    int bytesRead;

                    while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        downloaded += bytesRead;

                        if (totalBytes > 0)
                        {
                            var pct = (double)downloaded / totalBytes * 100;
                            var dlMB = downloaded / (1024.0 * 1024.0);
                            var totMB = totalBytes / (1024.0 * 1024.0);
                            lock (_lock)
                            {
                                _progress = pct;
                                _progressMessage = $"Downloading whisper-cli ({variant}): {dlMB:F1} / {totMB:F1} MB ({pct:F1}%)";
                            }
                        }
                    }

                    await fileStream.FlushAsync(cancellationToken);

                    // Reject truncated downloads
                    if (totalBytes > 0 && downloaded != totalBytes)
                    {
                        throw new InvalidOperationException(
                            $"Download incomplete: received {downloaded} of {totalBytes} bytes.");
                    }
                }

                // Make executable on Unix
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    using var chmod = System.Diagnostics.Process.Start("chmod", new[] { "+x", tempPath });
                    chmod?.WaitForExit(5000);
                }

                // Compute and log SHA256 for audit
                var sha256 = ComputeSha256(tempPath);
                _logger.LogInformation("Binary {Variant} SHA256: {Hash}", variant, sha256);

                // Validate the binary can actually run (catches missing shared libraries) before it replaces
                // the installed one, so a download that fails leaves a working binary in place.
                var problem = ValidateBinary(tempPath, variant);
                if (problem != null) return problem;

                File.Move(tempPath, BinaryPath, overwrite: true);

                // The cached launch verdict belongs to the file that was just replaced. Drop it so the next
                // status poll re-probes THIS binary instead of reporting the old one's failure. (Issue #185.)
                LocalBinaryHealth.Instance.Invalidate();
                return null;
            }
            finally
            {
                // Left behind by a broken download, a rejected build, or a file Windows keeps locked while it runs.
                try { File.Delete(tempPath); } catch (Exception ex) { _logger.LogDebug(ex, "Could not delete {Path}", tempPath); }
            }
        }

        /// <summary>
        /// Probes the downloaded binary to check it can actually launch.
        /// Returns null on success, or what is wrong on failure
        /// (e.g. missing shared libraries like libvulkan.so.1).
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns binary process for validation")]
        internal BinaryProblem? ValidateBinary(string binaryPath, string variant)
        {
            // AVX2 gate: `--help` exits before any AVX2 instruction executes, so an AVX2-compiled
            // binary on a non-AVX2 CPU would *pass* the probe and only crash later during real
            // transcription (SIGILL / exit 132). Catch it here so the cpu->noavx fallback fires
            // at download time. ARM hosts have no AVX concept and their binaries don't use it.
            if (VariantRequiresAvx2(variant)
                && RuntimeInformation.OSArchitecture != Architecture.Arm64
                && !DetectCpuHasAvx2())
            {
                _logger.LogWarning("Variant '{Variant}' requires AVX2 but this CPU lacks it — will fall back", variant);
                return new BinaryProblem("This CPU does not support AVX2 instructions, which this build requires.");
            }

            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = binaryPath,
                        Arguments = "--help",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };

                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(10000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return null; // Timeout is OK — GPU init can be slow, binary exists and launched
                }

                var stderr = stderrTask.GetAwaiter().GetResult();
                _ = stdoutTask.GetAwaiter().GetResult();

                // Exit code 127 = missing shared library (Linux dynamic linker error)
                if (process.ExitCode == 127)
                {
                    // Extract the missing library name from stderr
                    var match = System.Text.RegularExpressions.Regex.Match(
                        stderr, @"error while loading shared libraries:\s*(\S+?):");
                    var lib = match.Success ? match.Groups[1].Value : "a shared library";
                    var installHint = GetInstallHint(lib);
                    var isCpu = string.Equals(variant, "cpu", StringComparison.OrdinalIgnoreCase);
                    var suggestion = isCpu
                        ? $"Install it in your container ({installHint})."
                        : $"Try the CPU variant, or install the library in your container ({installHint}).";
                    return new BinaryProblem($"Missing {lib}.", suggestion, lib);
                }

                // 128+N = killed by signal N. 132 = SIGILL (illegal instruction) — the binary used
                // a CPU instruction (e.g. AVX) this CPU doesn't support. 134 = SIGABRT, 135 = SIGBUS.
                // Treat these as a validation failure so the fallback chain steps to a safer build.
                if (process.ExitCode == 132 || process.ExitCode == 134 || process.ExitCode == 135)
                {
                    return new BinaryProblem("The binary crashed on launch (illegal instruction). This CPU likely "
                         + "lacks an instruction set (e.g. AVX) the build requires.");
                }

                return null; // Any other exit code is fine (--help may return non-zero on some builds)
            }
            catch (Exception ex)
            {
                // It never ran, so it must not replace a build that does.
                _logger.LogWarning(ex, "The downloaded whisper-cli could not be started");
                return new BinaryProblem($"The binary could not be started: {ex.Message}");
            }
        }

        /// <summary>
        /// Probes the binary the LOCAL worker would actually execute — the configured path, else the
        /// auto-downloaded one — and returns the launch error to show the
        /// admin, or null when it starts fine (or when nothing is installed, which
        /// <see cref="SetupStatus.BinaryFound"/> already reports). Same <c>--help</c> probe
        /// <see cref="ValidateBinary"/> uses at download time; only the wording differs, because here the
        /// admin already had a working binary and the fix is on their side. (Issue #185.)
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns the installed binary; the exit-code-to-message mapping (DescribeLaunchFailure) is unit-tested")]
        public string? ProbeInstalledBinaryLaunch()
        {
            var config = Plugin.Instance?.Configuration;
            string? path = null;
            if (config != null && !string.IsNullOrEmpty(config.WhisperBinaryPath) && File.Exists(config.WhisperBinaryPath))
                path = config.WhisperBinaryPath;
            else if (File.Exists(BinaryPath))
                path = BinaryPath;

            // No managed binary: whatever is left is a PATH one, and GetStatus only counts that as found
            // because IsWhisperInPath already ran --help and saw exit 0. Nothing to add.
            if (path == null) return null;

            var probe = RunLaunchProbe(path);
            return probe is null ? null : DescribeLaunchFailure(probe.Value.ExitCode, probe.Value.Stderr);
        }

        /// <summary>
        /// Runs <c>--help</c> against <paramref name="binaryPath"/> and returns its exit code and stderr, or
        /// null when the probe could not decide — it timed out (a GPU build can take several seconds to
        /// initialise drivers, and reaching the timeout still proves the process LAUNCHED) or the spawn
        /// itself threw. Null therefore always means "no launch failure proven", never "broken".
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns a process")]
        private (int ExitCode, string Stderr)? RunLaunchProbe(string binaryPath)
        {
            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = binaryPath,
                        Arguments = "--help",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };

                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(10000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return null;
                }

                var stderr = stderrTask.GetAwaiter().GetResult();
                _ = stdoutTask.GetAwaiter().GetResult();
                return (process.ExitCode, stderr);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Binary launch probe failed: {Error}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Maps a launch probe's exit code to the message the setup page shows for an ALREADY-INSTALLED
        /// binary that can no longer start. Separate wording from <see cref="ValidateBinary"/>, which talks
        /// about falling back to another download variant: by this point the admin has a binary that used to
        /// work, so the message names what left the container and both ways out. Returns null for every
        /// other exit code — some whisper-cli builds exit non-zero on <c>--help</c>, which proves nothing.
        /// Pure, so the wording is unit-testable. (Issue #185.)
        /// </summary>
        internal static string? DescribeLaunchFailure(int exitCode, string? stderr)
        {
            if (exitCode == 127)
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    stderr ?? string.Empty, @"error while loading shared libraries:\s*(\S+?):");
                var lib = match.Success ? match.Groups[1].Value : "a shared library";
                // A missing CUDA userspace library is not an apt-install away inside the container: it is
                // bind-mounted by the NVIDIA container runtime, so name that instead of the toolkit hint.
                var fix = lib.StartsWith("libcuda", StringComparison.OrdinalIgnoreCase)
                    ? "start the container with the NVIDIA runtime, or re-download the CPU variant on the WhisperSubs settings page"
                    : $"install the library in the container ({GetInstallHint(lib)}), or re-download the CPU variant on the WhisperSubs settings page";
                return $"The installed whisper-cli cannot start: missing {lib}. "
                     + $"Every local transcription will fail until this is fixed — {fix}.";
            }

            if (exitCode == 132 || exitCode == 134 || exitCode == 135)
            {
                return $"The installed whisper-cli crashes on launch (exit {exitCode}, illegal instruction). "
                     + "This CPU lacks an instruction set the build requires — re-download the "
                     + "\"CPU (Compatibility)\" / noavx variant on the WhisperSubs settings page.";
            }

            return null;
        }

        /// <summary>
        /// Maps a binary variant to the next more-compatible variant when the current one fails
        /// to launch (missing GPU userspace lib or missing libgomp). GPU variants degrade to a
        /// CPU build; the OpenMP-linked CPU build degrades to the self-contained "noavx" build.
        /// Returns null when there is no further fallback ("noavx" is the terminal sink).
        /// The chain is acyclic and converges on "noavx" -> null, so callers can walk it safely.
        /// </summary>
        internal static string? GetFallbackVariant(string variant) => variant switch
        {
            "cuda12" or "vulkan" => "cpu",
            "cuda12-noavx" or "vulkan-noavx" or "rocm" => "noavx",
            // The cpu build (x64 and arm64) links libgomp (OpenMP) for performance. If that
            // library is missing (minimal containers), fall back to the self-contained noavx
            // build, compiled with -DGGML_OPENMP=OFF, which has no such dependency. The arm64
            // asset is resolved by platform, so "noavx" covers both architectures.
            "cpu" => "noavx",
            _ => null
        };

        /// <summary>
        /// Whether the given variant's prebuilt binary was compiled with AVX2 instructions.
        /// These crash with SIGILL (exit 132) on CPUs that lack AVX2. The "*-noavx" builds use
        /// only SSE4.2 and are safe everywhere. ARM builds have no AVX and are always safe.
        /// </summary>
        /// <summary>
        /// Whether the installed binary came from an older release than the one running, which means a
        /// binary fix shipped since then has not reached this install. Advisory only: the plugin never
        /// silently re-downloads, matching the deliberate choice made for models.
        /// </summary>
        /// <remarks>
        /// False unless the binary was auto-downloaded: a manual path or a PATH binary belongs to the
        /// admin. False when either version is absent or unparseable, so a download predating this
        /// tracking is never reported as stale. (Issue #176.)
        /// </remarks>
        internal static bool IsBinaryFromOlderRelease(bool isAutoDownloaded, string? installedVersion, string? runningVersion)
        {
            if (!isAutoDownloaded) return false;
            if (string.IsNullOrWhiteSpace(installedVersion) || string.IsNullOrWhiteSpace(runningVersion)) return false;
            if (!Version.TryParse(installedVersion, out var installed)) return false;
            if (!Version.TryParse(runningVersion, out var running)) return false;
            return installed < running;
        }

        internal static bool VariantRequiresAvx2(string variant) => variant switch
        {
            "cpu" or "cuda12" or "vulkan" or "rocm" => true,
            _ => false   // noavx, cuda12-noavx, vulkan-noavx, unknown
        };

        /// <summary>
        /// Parses Linux /proc/cpuinfo content and returns true if the CPU advertises AVX2.
        /// The prebuilt cpu/cuda12/vulkan binaries are compiled with AVX2+FMA+F16C, and AVX2 is the
        /// discriminator: every x86 CPU with AVX2 also has FMA and F16C, so checking AVX2 alone is
        /// sufficient (and a CPU with plain AVX but no AVX2 — e.g. Ivy Bridge — must NOT pass).
        /// Pure/testable — the file read happens in <see cref="DetectCpuHasAvx2"/>.
        /// </summary>
        internal static bool CpuInfoHasAvx2(string cpuInfoContent)
        {
            if (string.IsNullOrEmpty(cpuInfoContent)) return false;

            foreach (var line in cpuInfoContent.Split('\n'))
            {
                if (!line.StartsWith("flags", StringComparison.OrdinalIgnoreCase)) continue;

                // flags are space-separated; match "avx2" as a whole token (an exact-token check
                // avoids matching unrelated substrings such as "avx512..." that don't contain a
                // bare "avx2" token).
                var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var token in tokens)
                {
                    if (string.Equals(token, "avx2", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Reads /proc/cpuinfo and reports whether the host CPU supports AVX2. Returns true on any
        /// non-Linux platform or read failure (fail-open: don't wrongly steer users away from the
        /// faster build when we can't tell — the download-time validation still catches a real crash).
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Reads host /proc/cpuinfo")]
        private static bool DetectCpuHasAvx2()
        {
            try
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return true;
                if (!File.Exists("/proc/cpuinfo")) return true;
                return CpuInfoHasAvx2(File.ReadAllText("/proc/cpuinfo"));
            }
            catch
            {
                return true; // can't determine — don't block the default recommendation
            }
        }

        /// <summary>
        /// Returns an apt-install hint for a missing shared library.
        /// </summary>
        internal static string GetInstallHint(string libraryName) => libraryName switch
        {
            "libgomp.so.1" => "e.g. 'apt install libgomp1'",
            "libvulkan.so.1" => "e.g. 'apt install libvulkan1'",
            "libcuda.so.1" or "libcudart.so.12" => "e.g. install the NVIDIA CUDA toolkit",
            "libamdhip64.so" => "e.g. install the AMD ROCm runtime",
            _ => $"e.g. 'apt install' the package providing {libraryName}"
        };

        internal static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            var hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static bool IsWhisperInPath()
        {
            // "main" excluded — too generic a name, risks matching wrong binaries on Windows
            foreach (var name in new[] { "whisper-cli", "whisper" })
            {
                try
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = name,
                        Arguments = "--help",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (p != null)
                    {
                        // Drain redirected streams to avoid deadlock
                        p.StandardOutput.ReadToEnd();
                        p.StandardError.ReadToEnd();

                        if (!p.WaitForExit(5000))
                        {
                            try { p.Kill(); } catch { }
                            continue;
                        }
                        if (p.ExitCode == 0) return true;
                    }
                }
                catch { /* not found in PATH */ }
            }
            return false;
        }
    }

    public class SetupStatus
    {
        public bool BinaryFound { get; set; }
        public bool BinaryFoundInPath { get; set; }
        public string? BinaryPath { get; set; }
        public bool ModelFound { get; set; }
        public string? ModelPath { get; set; }
        public string Platform { get; set; } = "";
        public bool SetupComplete { get; set; }

        /// <summary>
        /// Why the installed binary cannot start, or null when it launches fine (and when none is
        /// installed — <see cref="BinaryFound"/> covers that). Non-null forces
        /// <see cref="SetupComplete"/> false: the file existing is not the same as it running. (Issue #185.)
        /// </summary>
        public string? BinaryLaunchError { get; set; }

        public string InstalledVariant { get; set; } = "";

        /// <summary>Display name of the installed build, empty when the binary in use is not the plugin's download.</summary>
        public string InstalledVariantName { get; set; } = "";

        /// <summary>Why another build than the chosen one is installed, empty when no fallback happened.</summary>
        public string FallbackNote { get; set; } = "";

        /// <summary>The plugin release the installed binary was downloaded from, empty when unknown.</summary>
        public string InstalledBinaryVersion { get; set; } = "";

        /// <summary>The plugin version running now, so a client can compare without knowing it.</summary>
        public string PluginVersion { get; set; } = "";

        /// <summary>
        /// True when the binary was downloaded by an older release than the one running. Advisory only:
        /// the plugin never silently re-downloads, matching the deliberate choice made for models.
        /// </summary>
        public bool BinaryFromOlderRelease { get; set; }

        public GpuInfo Gpu { get; set; } = new();
    }

    public class GpuInfo
    {
        public bool HasNvidia { get; set; }
        public bool HasCudaLibrary { get; set; }
        public bool HasAmdGpu { get; set; }
        public bool HasRocmLibrary { get; set; }
        public bool HasRenderDevice { get; set; }
        public bool HasVulkanLibrary { get; set; }
        public bool HasOpenMP { get; set; }
        /// <summary>True if the CPU supports AVX2 (or is ARM, where AVX is N/A). When false, only
        /// the "*-noavx" binary variants will run — the others (built with AVX2) crash with SIGILL.
        /// The property name stays "HasAvx" because it is the JSON/UI contract read by
        /// Web/configPage.html; it semantically means "the AVX2-class instructions the prebuilt
        /// binaries require are present."</summary>
        public bool HasAvx { get; set; } = true;
        public string RecommendedVariant { get; set; } = "cpu";
    }

    public class DownloadProgress
    {
        public string Operation { get; set; } = "";
        public double Percent { get; set; }
        public string Message { get; set; } = "";
        public bool IsRunning { get; set; }
        public string? Error { get; set; }
    }
}
