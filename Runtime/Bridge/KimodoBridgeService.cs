using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace KimodoBridge
{
    public sealed class KimodoBridgeKmbAttachment
    {
        public int Index { get; internal set; }
        public int Offset { get; internal set; }
        public string Purpose { get; internal set; }
        public byte[] MotionBytes { get; internal set; }
        public KimodoRawMotionData MotionData { get; internal set; }
        public int StartFrame { get; internal set; }
        public int EndFrameExclusive { get; internal set; }
    }

    public sealed class KimodoBridgeService : IDisposable, IKimodoGenerationTransport, IKimodoModelConfigurationTransport
    {
        // The editor command job id is propagated to the TCP task so status
        // queries can use one stable identifier across both layers.
        internal static readonly AsyncLocal<string> GenerationTaskIdContext = new AsyncLocal<string>();
        internal static readonly AsyncLocal<Action<string>> GenerationRequestPayloadContext = new AsyncLocal<Action<string>>();
        internal static readonly AsyncLocal<Action<byte[]>> GenerationRequestBinaryPayloadContext = new AsyncLocal<Action<byte[]>>();
        private sealed class ActiveLogPump
        {
            public string Path = string.Empty;
            public BridgeLogPump Pump;
        }

        private sealed class ResolvedRuntimeContext
        {
            public string RuntimeRoot = string.Empty;
            public string LauncherPath = string.Empty;
            public bool? EnableKimodoStaticGraph;
            public string MocapRepositoryPath = string.Empty;
            public string FlowHmrPythonPath = string.Empty;
        }

        private enum ExistingServerProbeResult
        {
            NotResponding,
            Healthy
        }

        private static readonly object RegistryLock = new object();
        private static readonly HashSet<KimodoBridgeService> Registry = new HashSet<KimodoBridgeService>();
        private static readonly Lazy<BridgeProcessManager> GlobalProcessManager =
            new Lazy<BridgeProcessManager>(
                () => new BridgeProcessManager(CreatePlatformProcess()),
                LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<KimodoBridgeService> SharedInstance =
            new Lazy<KimodoBridgeService>(() => new KimodoBridgeService(true), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly SemaphoreSlim ServerStartupGate = new SemaphoreSlim(1, 1);
        private static readonly object LogPumpLock = new object();
        private static readonly Dictionary<string, List<ActiveLogPump>> SharedLogPumps =
            new Dictionary<string, List<ActiveLogPump>>(StringComparer.OrdinalIgnoreCase);
        private static SynchronizationContext sharedLogPumpContext;

        private readonly BridgeProtocolClient protocolClient;
        private readonly BridgeProcessManager processManager;
        private readonly SemaphoreSlim lifecycleGate = new SemaphoreSlim(1, 1);
        private readonly SynchronizationContext creationContext;
        private readonly bool isDefaultSession;

        private string currentHost = DefaultHost;
        private int currentPort = -1;
        private string currentRuntimeRoot = string.Empty;
        private string textEncoderStatusMessage = string.Empty;
        private int sessionVersion;
        private int stopRequested;
        private int disposeStarted;
        private bool explicitSessionOpened;
        private string protocolSessionId = "session:default";

        private const string DefaultHost = "127.0.0.1";

        private KimodoBridgeService(bool isDefaultSession)
        {
            this.isDefaultSession = isDefaultSession;
            protocolClient = new BridgeProtocolClient();
            processManager = GlobalProcessManager.Value;
            creationContext = SynchronizationContext.Current;
            lock (RegistryLock)
            {
                Registry.Add(this);
            }
        }

        public static KimodoBridgeService Shared => SharedInstance.Value;

        public static KimodoBridgeService CreateOwned()
        {
            return new KimodoBridgeService(false);
        }

        public bool IsConnected => protocolClient.IsConnected;
        public bool IsDefaultSession => isDefaultSession;
        public bool IsDisposed => Volatile.Read(ref disposeStarted) != 0;
        public string TextEncoderStatusMessage => Volatile.Read(ref textEncoderStatusMessage) ?? string.Empty;

        public Task<KimodoGenerationResultDto> GenerateAsync(
            string prompt,
            float durationSeconds,
            CancellationToken token = default)
        {
            return GenerateAsync(
                new KimodoGenerationRequestDto
                {
                    prompt = prompt ?? string.Empty,
                    duration = durationSeconds
                },
                progress: null,
                token);
        }

        public Task<KimodoGenerationResultDto> GenerateAsync(
            KimodoGenerationRequestDto request,
            CancellationToken token = default)
        {
            return GenerateAsync(request, progress: null, token);
        }

        Task<KimodoGenerationResultDto> IKimodoGenerationTransport.SendGenerateAsync(
            KimodoGenerationRequestDto request,
            Action<string> progress,
            CancellationToken token)
        {
            return GenerateAsync(request, progress, token);
        }

        Task<JObject> IKimodoModelConfigurationTransport.ListModelConfigurationsAsync(
            string model,
            string textEncoderMode,
            string modelsRoot,
            Action<string> progress,
            CancellationToken token)
        {
            return ListModelConfigurationsAsync(model, textEncoderMode, modelsRoot, progress, token);
        }

        internal async Task WarmupAsync(
            Action<string> progress,
            CancellationToken token)
        {
            await EnsureConnectedAsync(progress, token).ConfigureAwait(false);
        }

        internal async Task<JObject> ListModelConfigurationsAsync(
            string model,
            string textEncoderMode,
            string modelsRoot,
            Action<string> progress,
            CancellationToken token)
        {
            ThrowIfStopRequested();
            await EnsureConnectedAsync(progress, token).ConfigureAwait(false);
            BridgeProtocolResponse response = await protocolClient.ListModelConfigurationsAsync(
                currentHost,
                currentPort,
                model,
                textEncoderMode,
                modelsRoot,
                token).ConfigureAwait(false);
            return RequireDoneResponse(response, "Bridge model list returned no response.", "Bridge model list request failed.");
        }

        internal async Task<JObject> AnalyzeMocapAsync(
            string mediaPath,
            string person,
            bool enableCamera,
            double? simulateFreeVramGb,
            CancellationToken token)
        {
            ThrowIfStopRequested();
            await EnsureConnectedAsync(null, token).ConfigureAwait(false);
            BridgeProtocolResponse response = await protocolClient.AnalyzeMocapAsync(
                currentHost, currentPort, mediaPath, person, enableCamera, simulateFreeVramGb, token).ConfigureAwait(false);
            JObject header = RequireDoneResponse(response, "QuickServer returned no Mocap analysis.", "Mocap analysis failed.");
            if (string.Equals(header.Value<string>("output_format"), "kmb_attachments_v1", StringComparison.OrdinalIgnoreCase))
            {
                IReadOnlyList<KimodoBridgeKmbAttachment> attachments = ParseKmbAttachments(
                    header, response?.BinaryPayload ?? Array.Empty<byte>());
                KimodoBridgeKmbAttachment motion = attachments.FirstOrDefault(item =>
                    string.Equals(item.Purpose, "flowhmr_motion", StringComparison.OrdinalIgnoreCase)) ?? attachments.FirstOrDefault();
                if (motion == null)
                    throw new InvalidOperationException("FlowHMR response contains no motion attachment.");
                header["kmb_payload_base64"] = Convert.ToBase64String(motion.MotionBytes);
                header["kmb_frame_count"] = motion.MotionData.FrameCount;
            }
            return header;
        }

        public async Task<JObject> GetStatusAsync(string taskId, CancellationToken token = default)
        {
            ThrowIfStopRequested();
            await EnsureConnectedAsync(null, token).ConfigureAwait(false);
            BridgeProtocolResponse response = await protocolClient.GetStatusAsync(
                currentHost, currentPort, taskId, token).ConfigureAwait(false);
            return response?.Header ?? new JObject { ["status"] = "idle" };
        }
        internal async Task<KimodoGenerationResultDto> GenerateAsync(
            KimodoGenerationRequestDto request,
            Action<string> progress,
            CancellationToken token)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            ThrowIfStopRequested();
            int requestSessionVersion = Volatile.Read(ref sessionVersion);
            string taskId = string.Empty;
            try
            {
                ThrowIfStopRequested();
                ThrowIfSessionChanged(requestSessionVersion);
                await EnsureConnectedAsync(progress, token).ConfigureAwait(false);
                ThrowIfSessionChanged(requestSessionVersion);

                if (string.IsNullOrWhiteSpace(request.task_id))
                {
                    request.task_id = GenerationTaskIdContext.Value;
                }
                if (string.IsNullOrWhiteSpace(request.task_id))
                {
                    request.task_id = Guid.NewGuid().ToString("N");
                }

                taskId = request.task_id;
                EmitDebugLog(
                    $"[KimodoBridge] Generate request: host={currentHost}:{currentPort}, " +
                    $"taskId='{request.task_id}', " +
                    $"promptLen={(request.prompt ?? string.Empty).Length}, " +
                    $"duration={(request.duration.HasValue ? request.duration.Value.ToString("F3") : "<stream>")}, " +
                    $"steps={request.steps}, seed={(request.seed.HasValue ? request.seed.Value.ToString() : "null")}, " +
                    $"model='{request.model ?? string.Empty}', text_encoder_mode='{request.text_encoder_mode ?? string.Empty}', " +
                    $"simulate_free_vram_gb={(request.simulate_free_vram_gb.HasValue ? request.simulate_free_vram_gb.Value.ToString() : "auto")}, " +
                    $"models_root='{request.models_root ?? string.Empty}'");

                Task<BridgeProtocolResponse> protocolTask = SendGenerateRequestAsync(request, progress, CancellationToken.None);
                BridgeProtocolResponse response = await AwaitGenerateCompletionAsync(protocolTask, taskId, token).ConfigureAwait(false);

                JObject header = response?.Header;
                string status = header?.Value<string>("status") ?? string.Empty;
                string responseMessage = header?.Value<string>("message") ?? string.Empty;
                string outputFormat = header?.Value<string>("output_format") ?? string.Empty;
                string motionJson = header?.Value<string>("motion_json_compact");
                string analysisJson = header?["analysis"]?.ToString(Newtonsoft.Json.Formatting.None);
                string errorCode = header?.Value<string>("error_code") ?? string.Empty;
                string resolvedEncoderMode = header?.Value<string>("text_encoder_mode") ?? string.Empty;
                string resolvedEncoderRoute = header?.Value<string>("text_encoder_route") ?? string.Empty;
                string resolvedEncoderDevice = header?.Value<string>("text_encoder_device") ?? string.Empty;
                string resolvedEncoderReason = header?.Value<string>("text_encoder_reason") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(resolvedEncoderRoute) || !string.IsNullOrWhiteSpace(resolvedEncoderDevice))
                {
                    Volatile.Write(
                        ref textEncoderStatusMessage,
                        $"Resolved: {resolvedEncoderMode} / {resolvedEncoderRoute} / {resolvedEncoderDevice} ({resolvedEncoderReason})");
                }
                EmitDebugLog(
                    $"[KimodoBridge] Generate response: status='{status}', format='{outputFormat}', hasJson={!string.IsNullOrWhiteSpace(motionJson)}, " +
                    $"hasBinary={(response?.BinaryPayload != null && response.BinaryPayload.Length > 0)}, message='{responseMessage}', " +
                    $"frames=[{header?.Value<int?>("start_frame") ?? 0},{header?.Value<int?>("end_frame_exclusive") ?? 0}), " +
                    $"text_encoder='{resolvedEncoderMode}/{resolvedEncoderRoute}/{resolvedEncoderDevice}'");

                if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    throw new OperationCanceledException(
                        string.IsNullOrWhiteSpace(responseMessage) ? "Bridge generation cancelled." : responseMessage);
                }

                if (!string.Equals(status, "done", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception(
                        $"Unexpected bridge response status: {status}. error_code={errorCode}. message={responseMessage}");
                }

                if (string.Equals(outputFormat, "kmb_v1", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] payload = response.BinaryPayload ?? Array.Empty<byte>();
                    byte[] motionPayload = payload;
                    KimodoRawMotionData motionData = null;
                    if (motionPayload.Length > 0 &&
                        !KimodoRawMotionUtility.TryParseFlatBuffer(motionPayload, out motionData, out string parseError))
                    {
                        throw new Exception($"Failed to parse bridge KMB: {parseError}");
                    }
                    ReportProgress(progress, "Bridge generation complete.");
                    return new KimodoGenerationResultDto
                    {
                        motionData = motionData,
                        motionBytes = motionPayload,
                        mp4Path = header?.Value<string>("mp4_path"),
                        motionFormat = outputFormat,
                        rawStatus = status,
                        message = string.IsNullOrWhiteSpace(responseMessage) ? "Bridge generation complete." : responseMessage,
                        motionRepFingerprint = header?.Value<string>("motion_rep_fingerprint") ?? string.Empty,
                        resolvedSeed = header?.Value<int?>("resolved_seed"),
                        startFrame = header?.Value<int?>("start_frame") ?? 0,
                        endFrameExclusive = header?.Value<int?>("end_frame_exclusive") ?? 0,
                        ardyPlaybackReserveSeconds = header?.Value<double?>("ardy_playback_reserve_seconds"),
                        analysisJson = analysisJson
                    };
                }

                if (string.Equals(outputFormat, "kmb_attachments_v1", StringComparison.OrdinalIgnoreCase))
                {
                    IReadOnlyList<KimodoBridgeKmbAttachment> attachments = ParseKmbAttachments(
                        header,
                        response?.BinaryPayload ?? Array.Empty<byte>());
                    KimodoBridgeKmbAttachment first =
                        attachments.FirstOrDefault(item => string.Equals(item.Purpose, "final", StringComparison.OrdinalIgnoreCase)) ??
                        (attachments.Count > 0 ? attachments[0] : null);
                    KimodoBridgeKmbAttachment debug = attachments.FirstOrDefault(
                        item => string.Equals(item.Purpose, "debug", StringComparison.OrdinalIgnoreCase));
                    ReportProgress(progress, "Bridge KMB analysis complete.");
                    return new KimodoGenerationResultDto
                    {
                        motionJsonCompact = first?.MotionData != null
                            ? KimodoRawMotionUtility.ToCompactJson(first.MotionData)
                            : string.Empty,
                        motionData = first?.MotionData,
                        motionBytes = first?.MotionBytes,
                        motionFormat = outputFormat,
                        rawStatus = status,
                        message = string.IsNullOrWhiteSpace(responseMessage) ? "Bridge KMB analysis complete." : responseMessage,
                        motionRepFingerprint = header?.Value<string>("motion_rep_fingerprint") ?? string.Empty,
                        resolvedSeed = header?.Value<int?>("resolved_seed"),
                        startFrame = first?.StartFrame ?? 0,
                        endFrameExclusive = first?.EndFrameExclusive ?? 0,
                        analysisJson = analysisJson,
                        mp4Path = header?.Value<string>("mp4_path"),
                        kmbAttachments = attachments,
                        debugMotionData = debug?.MotionData,
                        debugSegmentsJson = header?["debug_segments"]?.ToString(Newtonsoft.Json.Formatting.None),
                        debugConstraintsJson = header?["debug_constraints"]?.ToString(Newtonsoft.Json.Formatting.None)
                    };
                }

                if (string.IsNullOrWhiteSpace(motionJson))
                {
                    throw new Exception("Bridge completed without motion_json_compact.");
                }

                ReportProgress(progress, "Bridge generation complete.");
                return new KimodoGenerationResultDto
                {
                    motionJsonCompact = motionJson,
                    mp4Path = header?.Value<string>("mp4_path"),
                    motionFormat = string.IsNullOrWhiteSpace(outputFormat) ? "json_compact" : outputFormat,
                    rawStatus = status,
                    message = string.IsNullOrWhiteSpace(responseMessage) ? "Bridge generation complete." : responseMessage,
                    analysisJson = analysisJson
                };
            }
            catch (IOException exception) when (requestSessionVersion != Volatile.Read(ref sessionVersion))
            {
                ReportProgress(progress, "Server has been stopped.");
                EmitDebugLog("[KimodoBridge] Server has been stopped.");
                throw new OperationCanceledException("Server has been stopped.", exception);
            }
        }

        public Task CancelActiveAsync(CancellationToken token = default)
        {
            return CancelTaskAsync(string.Empty, token);
        }

        internal bool QueueCancelTask(string taskId)
        {
            if (!TryResolveCurrentEndpoint(out string host, out int port) || !protocolClient.IsConnected)
            {
                return false;
            }
            _ = protocolClient.TryCancelGenerateAsync(host, port, taskId, CancellationToken.None);
            return true;
        }

        public async Task StopAsync(CancellationToken token = default)
        {
            await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await ServerStartupGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await StopCurrentRuntimeCoreAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    ServerStartupGate.Release();
                }
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        private async Task StopCurrentRuntimeCoreAsync(CancellationToken token)
        {
            Volatile.Write(ref stopRequested, 1);
            Interlocked.Increment(ref sessionVersion);
            try
            {
                bool hasEndpoint = false;
                string host = DefaultHost;
                int port = -1;
                if (isDefaultSession && !string.IsNullOrWhiteSpace(currentRuntimeRoot))
                {
                    hasEndpoint = TryReadRuntimeEndpoint(currentRuntimeRoot, out host, out port);
                }
                if (!hasEndpoint)
                {
                    hasEndpoint = TryResolveCurrentEndpoint(out host, out port);
                }
                int serverProcessId = -1;
                if (isDefaultSession && !hasEndpoint)
                {
                    try
                    {
                        currentRuntimeRoot = ResolveRuntimeContext().RuntimeRoot;
                        hasEndpoint = TryReadRuntimeEndpoint(currentRuntimeRoot, out host, out port);
                    }
                    catch
                    {
                        // There may be no installed runtime to stop.
                    }
                }
                if (isDefaultSession &&
                    IsLoopbackHost(host) &&
                    !string.IsNullOrWhiteSpace(currentRuntimeRoot))
                {
                    BridgeEndpointResolver.TryReadServerProcessId(currentRuntimeRoot, out serverProcessId);
                }

                if (hasEndpoint)
                {
                    try
                    {
                        if (!protocolClient.IsConnected)
                        {
                            await protocolClient.ConnectAsync(host, port, token).ConfigureAwait(false);
                        }
                        await protocolClient.CloseSessionAsync(host, port, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Disconnect cleanup is the fallback for a lost server.
                    }
                }

                await protocolClient.DetachAsync().ConfigureAwait(false);
                if (isDefaultSession)
                {
                    await DetachOwnedConnectionsAsync().ConfigureAwait(false);
                    await StopLogPumpsAsync(currentRuntimeRoot, token).ConfigureAwait(false);
                    if (hasEndpoint)
                    {
                        await BridgeProcessManager.WaitUntilStoppedAsync(
                            host,
                            port,
                            serverProcessId,
                            BridgeRuntimeDefaults.ShutdownTimeoutMs,
                            BridgeRuntimeDefaults.PollIntervalMs,
                            token).ConfigureAwait(false);
                    }
                    processManager.DetachProcess();
                    DeleteServerPortFile();
                }
                ResetConnectionState();
            }
            finally
            {
                Volatile.Write(ref stopRequested, 0);
            }
        }

        private async Task EnsureConnectedAsync(Action<string> progress, CancellationToken token)
        {
            // This method is also reached by synchronous command wrappers. Resolve
            // all Editor-owned values before the first await so no Unity API call
            // is made after ConfigureAwait(false) resumes on a worker thread.
            ResolvedRuntimeContext context = ResolveRuntimeContext();
#if UNITY_EDITOR
            if (IsEditorRuntimeSyncRequired(context.RuntimeRoot))
            {
                ReportProgress(progress, "Synchronizing QuickServer runtime...");
                if (!TrySyncEditorRuntimeRoot(context.RuntimeRoot, out string syncMessage))
                {
                    throw new InvalidOperationException(syncMessage);
                }

                context = ResolveRuntimeContext();
                ReportProgress(progress, syncMessage);
            }
#endif
            await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (IsConnected && currentPort > 0 && (isDefaultSession || explicitSessionOpened))
                {
                    return;
                }

                await ServerStartupGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (IsConnected && currentPort > 0 && (isDefaultSession || explicitSessionOpened))
                    {
                        return;
                    }

                    currentRuntimeRoot = context.RuntimeRoot;

                    if (isDefaultSession)
                    {
                        await StopLogPumpsAsync(currentRuntimeRoot, token).ConfigureAwait(false);
                    }

                    if (TryReadRuntimeEndpoint(context.RuntimeRoot, out string host, out int port))
                    {
                        ExistingServerProbeResult existingProbe = await ProbeExistingServerAsync(
                            host,
                            port,
                            token).ConfigureAwait(false);
                        if (existingProbe == ExistingServerProbeResult.Healthy)
                        {
                            await EnsureProtocolSessionAsync(host, port, token).ConfigureAwait(false);
                            StartLogPumpsIfNeeded(currentRuntimeRoot, creationContext);
                            StartRuntimeLogPumpsIfNeeded(currentRuntimeRoot, creationContext);
                            ReportProgress(progress, $"Bridge attached to {host}:{port}.");
                            return;
                        }
                    }

                    bool runtimeProcessRunning =
                        BridgeEndpointResolver.TryReadServerProcessId(context.RuntimeRoot, out int runtimeProcessId) &&
                        BridgeProcessManager.IsProcessRunning(runtimeProcessId);
                    bool startupInProgress =
                        processManager.IsRunning ||
                        runtimeProcessRunning ||
                        File.Exists(Path.Combine(context.RuntimeRoot, ".bootstrap.lock"));

                    if (!startupInProgress)
                    {

                        StartLogPumpsIfNeeded(currentRuntimeRoot, creationContext);
                        processManager.Start(
                            context.LauncherPath,
                            ownerProcessId: Process.GetCurrentProcess().Id,
                            enableKimodoStaticGraph: context.EnableKimodoStaticGraph,
                            mocapRepositoryPath: context.MocapRepositoryPath,
                            flowHmrPythonPath: context.FlowHmrPythonPath);
                        ReportProgress(progress, "Bridge process launched.");
                    }
                    else
                    {
                        StartLogPumpsIfNeeded(currentRuntimeRoot, creationContext);
                        ReportProgress(progress, "Bridge process already exists. Waiting for QuickServer...");
                    }

                    ReportProgress(progress, "Waiting for QuickServer...");

                    await processManager.WaitUntilReadyAsync(
                        context.RuntimeRoot,
                        DefaultHost,
                        BridgeRuntimeDefaults.StartupTimeoutMs,
                        BridgeRuntimeDefaults.PollIntervalMs,
                        token).ConfigureAwait(false);

                    if (!TryReadRuntimeEndpoint(context.RuntimeRoot, out host, out port))
                    {
                        throw new Exception($"QuickServer started but serverport is missing under '{context.RuntimeRoot}'.");
                    }

                    await protocolClient.ConnectAsync(host, port, token).ConfigureAwait(false);
                    currentHost = host;
                    currentPort = port;
                    ExistingServerProbeResult probeAfterStart = await ProbeExistingServerAsync(
                        host,
                        port,
                        token).ConfigureAwait(false);
                    if (probeAfterStart != ExistingServerProbeResult.Healthy)
                    {
                        throw new InvalidOperationException("QuickServer started but failed its health probe.");
                    }
                    await EnsureProtocolSessionAsync(host, port, token).ConfigureAwait(false);
                    StartRuntimeLogPumpsIfNeeded(currentRuntimeRoot, creationContext);
                    ReportProgress(progress, $"Bridge attached to {host}:{port}.");
                }
                finally
                {
                    ServerStartupGate.Release();
                }
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        private async Task EnsureProtocolSessionAsync(string host, int port, CancellationToken token)
        {
            if (isDefaultSession || explicitSessionOpened)
            {
                return;
            }
            protocolSessionId = await protocolClient.OpenSessionAsync(host, port, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(protocolSessionId))
            {
                throw new InvalidOperationException("QuickServer did not return an explicit Session id.");
            }
            explicitSessionOpened = true;
        }

        private async Task<ExistingServerProbeResult> ProbeExistingServerAsync(
            string host,
            int port,
            CancellationToken token)
        {
            try
            {
                BridgeProtocolResponse response = await protocolClient.GetHelpAsync(host, port, token).ConfigureAwait(false);
                JObject header = RequireDoneResponse(response, "QuickServer health probe returned no response.", "QuickServer health probe failed.");
                currentHost = host;
                currentPort = port;

                string runningVersion = header.Value<string>("server_version") ?? string.Empty;
                EmitDebugLog(
                    $"[KimodoBridge] QuickServer probe: endpoint={host}:{port}, " +
                    $"runningVersion='{runningVersion}'.");

                return ExistingServerProbeResult.Healthy;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (IsNetworkConnectionFailure(exception))
                {
                    EmitDebugLog(
                        $"[KimodoBridge] Network connection failed at {host}:{port}. " +
                        "Retrying QuickServer connection...");
                }
                else
                {
                    EmitDebugLog($"[KimodoBridge] QuickServer probe failed at {host}:{port}: {exception.Message}");
                }

                await protocolClient.DetachAsync().ConfigureAwait(false);
                currentHost = DefaultHost;
                currentPort = -1;
                return ExistingServerProbeResult.NotResponding;
            }
        }

        private static bool IsNetworkConnectionFailure(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is SocketException || current is IOException)
                {
                    return true;
                }
            }

            return false;
        }

        private async Task<BridgeProtocolResponse> AwaitGenerateCompletionAsync(
            Task<BridgeProtocolResponse> protocolTask,
            string taskId,
            CancellationToken token)
        {
            if (!token.CanBeCanceled)
            {
                return await protocolTask.ConfigureAwait(false);
            }

            Task cancellationTask = Task.Delay(Timeout.Infinite, token);
            Task completed = await Task.WhenAny(protocolTask, cancellationTask).ConfigureAwait(false);
            if (completed == protocolTask)
            {
                return await protocolTask.ConfigureAwait(false);
            }

            await CancelTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            return await protocolTask.ConfigureAwait(false);
        }

        private Task<BridgeProtocolResponse> SendGenerateRequestAsync(
            KimodoGenerationRequestDto request,
            Action<string> progress,
            CancellationToken token)
        {
            return protocolClient.GenerateAsync(
                currentHost,
                currentPort,
                request,
                message => ReportProgress(progress, message),
                token);
        }

        private async Task CancelTaskAsync(string taskId, CancellationToken token)
        {
            if (!TryResolveCurrentEndpoint(out string host, out int port))
            {
                return;
            }

            try
            {
                await protocolClient.TryCancelGenerateAsync(host, port, taskId, token).ConfigureAwait(false);
            }
            catch
            {
                // best effort only
            }
        }

        private bool TryResolveCurrentEndpoint(out string host, out int port)
        {
            if (currentPort > 0 && !string.IsNullOrWhiteSpace(currentHost))
            {
                host = currentHost;
                port = currentPort;
                return true;
            }

            host = DefaultHost;
            port = -1;
            return false;
        }

        private bool TryReadRuntimeEndpoint(string runtimeRoot, out string host, out int port)
        {
            return BridgeEndpointResolver.TryReadServerEndpoint(runtimeRoot, DefaultHost, out host, out port, out _);
        }

        private static bool IsLoopbackHost(string host)
        {
            return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
        }

        private void DeleteServerPortFile()
        {
            if (string.IsNullOrWhiteSpace(currentRuntimeRoot))
            {
                return;
            }

            string path = BridgeEndpointResolver.GetServerPortFilePath(currentRuntimeRoot);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // best effort only
            }
        }

        private void ResetConnectionState()
        {
            currentHost = DefaultHost;
            currentPort = -1;
            currentRuntimeRoot = string.Empty;
            explicitSessionOpened = false;
            protocolSessionId = isDefaultSession ? "session:default" : string.Empty;
        }

        private void EmitDebugLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (creationContext != null)
            {
                creationContext.Post(_ => UnityEngine.Debug.Log(message), null);
                return;
            }

            Debug.Log(message);
        }

        private void ReportProgress(Action<string> progress, string message)
        {
            if (progress == null || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (creationContext != null)
            {
                creationContext.Post(_ => SafeInvokeProgress(progress, message), null);
                return;
            }

            SafeInvokeProgress(progress, message);
        }

        private static IReadOnlyList<KimodoBridgeKmbAttachment> ParseKmbAttachments(JObject header, byte[] payload)
        {
            if (header?["kmb_attachments"] is not JArray manifest || manifest.Count == 0)
            {
                throw new Exception("Bridge KMB attachment response has no manifest.");
            }

            int declaredLength = header.Value<int?>("byte_length") ?? payload.Length;
            if (declaredLength != payload.Length)
            {
                throw new Exception(
                    $"Bridge KMB attachment byte length mismatch: header={declaredLength}, payload={payload.Length}.");
            }

            var result = new List<KimodoBridgeKmbAttachment>(manifest.Count);
            int expectedOffset = 0;
            for (int index = 0; index < manifest.Count; index++)
            {
                if (manifest[index] is not JObject item || item.Value<int?>("index") != index)
                {
                    throw new Exception("Bridge KMB attachment indices must be contiguous and zero-based.");
                }

                int offset = item.Value<int?>("offset") ?? -1;
                int length = item.Value<int?>("byte_length") ?? 0;
                if (offset != expectedOffset || length <= 0 || offset > payload.Length - length)
                {
                    throw new Exception("Bridge KMB attachment offsets or lengths are invalid.");
                }

                var bytes = new byte[length];
                Buffer.BlockCopy(payload, offset, bytes, 0, length);
                if (!KimodoRawMotionUtility.TryParseFlatBuffer(bytes, out KimodoRawMotionData motion, out string parseError))
                {
                    throw new Exception($"Failed to parse bridge KMB attachment {index}: {parseError}");
                }

                int start = item.Value<int?>("start_frame") ?? 0;
                int end = item.Value<int?>("end_frame_exclusive") ?? motion.FrameCount;
                if (start < 0 || end < start || end > motion.FrameCount)
                {
                    throw new Exception(
                        $"Bridge KMB attachment {index} has invalid frame range [{start},{end}) for {motion.FrameCount} frames.");
                }
                result.Add(new KimodoBridgeKmbAttachment
                {
                    Index = index,
                    Offset = offset,
                    Purpose = item.Value<string>("purpose") ?? string.Empty,
                    MotionBytes = bytes,
                    MotionData = motion,
                    StartFrame = start,
                    EndFrameExclusive = end
                });
                expectedOffset += length;
            }

            if (expectedOffset != payload.Length)
            {
                throw new Exception("Bridge KMB attachment manifest does not cover the response payload.");
            }
            return result;
        }

        private static JObject RequireDoneResponse(
            BridgeProtocolResponse response,
            string emptyMessage,
            string failureMessage)
        {
            JObject header = response?.Header ?? throw new InvalidOperationException(emptyMessage);
            if (!string.Equals(header.Value<string>("status"), "done", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(header.Value<string>("message") ?? failureMessage);
            }
            return header;
        }

        private static void StartLogPumpsIfNeeded(string runtimeRoot, SynchronizationContext logContext)
        {
            if (string.IsNullOrWhiteSpace(runtimeRoot))
            {
                return;
            }
            string root = NormalizePathOrEmpty(runtimeRoot);
            if (string.IsNullOrWhiteSpace(root)) return;
            lock (LogPumpLock)
            {
                if (sharedLogPumpContext == null && logContext != null)
                {
                    sharedLogPumpContext = logContext;
                }
                if (!SharedLogPumps.TryGetValue(root, out List<ActiveLogPump> pumps))
                {
                    pumps = new List<ActiveLogPump>(5);
                    SharedLogPumps[root] = pumps;
                }
                StartLogPumpForPath(pumps, Path.Combine(root, "log", "bridge_message.log"), "[BridgeMessage]",
                    BridgeRuntimeDefaults.LogPumpWaitFileTimeoutMs * 3,
                    BridgeRuntimeDefaults.LogPumpMissingFilePollMinMs,
                    BridgeRuntimeDefaults.LogPumpMissingFilePollMinMs);
                StartLogPumpForPath(pumps, Path.Combine(root, "log", "setup.log"), "[Setup]");
            }
        }

        private static void StartRuntimeLogPumpsIfNeeded(string runtimeRoot, SynchronizationContext logContext)
        {
            StartLogPumpsIfNeeded(runtimeRoot, logContext);
            string root = NormalizePathOrEmpty(runtimeRoot);
            if (string.IsNullOrWhiteSpace(root)) return;
            lock (LogPumpLock)
            {
                if (!SharedLogPumps.TryGetValue(root, out List<ActiveLogPump> pumps)) return;
                StartLogPumpForPath(pumps, BridgeEndpointResolver.ResolveAttachLogPath(root), "[BridgeServer]");
            }
        }

        private static void StartLogPumpForPath(
            List<ActiveLogPump> pumps,
            string logPath,
            string tag,
            int? waitFileTimeoutMsOverride = null,
            int? missingFilePollMinMsOverride = null,
            int? missingFilePollMaxMsOverride = null)
        {
            if (string.IsNullOrWhiteSpace(logPath))
            {
                return;
            }

            string normalizedPath = NormalizePathOrEmpty(logPath);
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                return;
            }

            for (int i = 0; i < pumps.Count; i++)
            {
                if (string.Equals(pumps[i].Path, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            var pump = new BridgeLogPump();
            pumps.Add(new ActiveLogPump
            {
                Path = normalizedPath,
                Pump = pump
            });
            pump.Start(
                normalizedPath,
                line => EmitSharedLogLine($"{tag} {line}"),
                waitFileTimeoutMsOverride,
                missingFilePollMinMsOverride,
                missingFilePollMaxMsOverride);
        }

        private static async Task StopLogPumpsAsync(string runtimeRoot, CancellationToken token)
        {
            string root = NormalizePathOrEmpty(runtimeRoot);
            if (string.IsNullOrWhiteSpace(root)) return;
            ActiveLogPump[] pumps;
            lock (LogPumpLock)
            {
                if (!SharedLogPumps.TryGetValue(root, out List<ActiveLogPump> active)) return;
                pumps = active.ToArray();
                SharedLogPumps.Remove(root);
            }

            for (int i = 0; i < pumps.Length; i++)
            {
                try
                {
                    await pumps[i].Pump.StopAsync(token: token).ConfigureAwait(false);
                }
                catch
                {
                    // best effort only
                }
                finally
                {
                    try { pumps[i].Pump.Dispose(); } catch { }
                }
            }
        }

        private static void EmitSharedLogLine(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            SynchronizationContext context;
            lock (LogPumpLock)
            {
                context = sharedLogPumpContext;
            }
            if (context != null)
            {
                context.Post(_ => Debug.Log(message), null); 
                return;
            }
            Debug.Log(message);
        }

        private static void SafeInvokeProgress(Action<string> callback, string message)
        {
            try
            {
                callback?.Invoke(message);
            }
            catch
            {
                // ignore callback failures
            }
        }

        private static string NormalizePathOrEmpty(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return string.Empty;
            }
        }

        private void ThrowIfSessionChanged(int expectedSessionVersion)
        {
            if (expectedSessionVersion != Volatile.Read(ref sessionVersion))
            {
                throw new OperationCanceledException("Bridge was stopped while this generation request was waiting.");
            }
        }

        private void ThrowIfStopRequested()
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException(nameof(KimodoBridgeService));
            }
            if (Volatile.Read(ref stopRequested) != 0)
            {
                throw new OperationCanceledException("Bridge is stopping.");
            }
        }

        private static async Task DetachOwnedConnectionsAsync()
        {
            KimodoBridgeService[] snapshot;
            lock (RegistryLock)
            {
                snapshot = new List<KimodoBridgeService>(Registry).FindAll(item => !item.isDefaultSession).ToArray();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    await snapshot[i].protocolClient.DetachAsync().ConfigureAwait(false);
                    snapshot[i].ResetConnectionState();
                }
                catch
                {
                    // The server is already closing; disconnect cleanup is sufficient.
                }
            }
        }

        public async Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            {
                return;
            }
            try
            {
                if (!isDefaultSession)
                {
                    await StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                await protocolClient.DisposeAsync().ConfigureAwait(false);
                lifecycleGate.Dispose();
                lock (RegistryLock)
                {
                    Registry.Remove(this);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
            {
                return;
            }
            protocolClient.Dispose();
            lock (RegistryLock)
            {
                Registry.Remove(this);
            }
        }

        private static IBridgePlatformProcess CreatePlatformProcess()
        {
            RuntimePlatform platform = Application.platform;
            if (platform == RuntimePlatform.WindowsEditor || platform == RuntimePlatform.WindowsPlayer)
            {
                return new WindowsBridgePlatformProcess();
            }

            if (platform == RuntimePlatform.OSXEditor || platform == RuntimePlatform.OSXPlayer)
            {
                return new MacBridgePlatformProcess();
            }

            if (platform == RuntimePlatform.LinuxEditor || platform == RuntimePlatform.LinuxPlayer)
            {
                return new LinuxBridgePlatformProcess();
            }

            throw new PlatformNotSupportedException($"Unsupported bridge platform: {platform}");
        }

        private static ResolvedRuntimeContext ResolveRuntimeContext()
        {
            string runtimeRoot;
            bool? enableKimodoStaticGraph = null;
            string mocapRepositoryPath = string.Empty;
            string flowHmrPythonPath = string.Empty;
#if UNITY_EDITOR
            runtimeRoot = ResolveEditorRuntimeRootOrThrow();
            enableKimodoStaticGraph = ResolveEditorKimodoStaticGraphEnabled();
            mocapRepositoryPath = KimodoEditorRuntimeHooks.ResolveMocapRepositoryPath();
            flowHmrPythonPath = KimodoEditorRuntimeHooks.ResolveFlowHmrPythonPath();
#else
            runtimeRoot = KimodoRuntimeBootstrapUtility.EnsureRuntimeRootForCurrentMode(
                Path.GetFullPath(Path.Combine(Application.streamingAssetsPath, "NvlabKimodoQuickServer~")));
            if (string.IsNullOrWhiteSpace(runtimeRoot) || !Directory.Exists(runtimeRoot))
            {
                throw new DirectoryNotFoundException($"Bridge runtime root not found: {runtimeRoot}");
            }
#endif

            string launcherPath = BridgeLauncherResolver.ResolveStartScript(runtimeRoot);
            if (string.IsNullOrWhiteSpace(launcherPath) || !File.Exists(launcherPath))
            {
                throw new FileNotFoundException(
                    $"Bridge launcher not found under runtime root: {runtimeRoot}. Expected run_server.bat or run_server.sh.");
            }

            return new ResolvedRuntimeContext
            {
                RuntimeRoot = Path.GetFullPath(runtimeRoot),
                LauncherPath = Path.GetFullPath(launcherPath),
                EnableKimodoStaticGraph = enableKimodoStaticGraph,
                MocapRepositoryPath = mocapRepositoryPath,
                FlowHmrPythonPath = flowHmrPythonPath
            };
        }

#if UNITY_EDITOR
        private static string ResolveEditorRuntimeRootOrThrow()
        {
            string runtimeRoot = KimodoEditorRuntimeHooks.ResolveRuntimeRootOrThrow();
            if (!string.IsNullOrWhiteSpace(runtimeRoot))
            {
                return Path.GetFullPath(runtimeRoot);
            }

            throw new InvalidOperationException("Editor runtime root resolve returned an empty path.");
        }

        private static bool IsEditorRuntimeSyncRequired(string runtimeRoot)
        {
            return KimodoEditorRuntimeHooks.IsRuntimeSyncRequired(runtimeRoot);
        }

        private static bool TrySyncEditorRuntimeRoot(string runtimeRoot, out string message)
        {
            return KimodoEditorRuntimeHooks.TrySyncRuntimeRoot(runtimeRoot, out message);
        }

        private static bool ResolveEditorKimodoStaticGraphEnabled()
        {
            return KimodoEditorRuntimeHooks.ResolveStaticGraphEnabled();
        }
#endif
    }
}

