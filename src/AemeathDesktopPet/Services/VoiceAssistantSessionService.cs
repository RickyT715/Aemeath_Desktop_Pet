using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Testable audio capture seam implemented by NAudio VoiceInputService in production.
/// </summary>
public interface IAudioCaptureSource : IDisposable
{
    bool IsRecording { get; }
    event Action<float>? AudioLevelChanged;
    void StartRecording();
    byte[] StopRecording();
}

/// <summary>
/// Production adapter wrapping NAudio VoiceInputService.
/// </summary>
public sealed class VoiceInputAudioCaptureSource : IAudioCaptureSource
{
    private readonly VoiceInputService _inner;

    public bool IsRecording => _inner.IsRecording;

    public event Action<float>? AudioLevelChanged
    {
        add => _inner.AudioLevelChanged += value;
        remove => _inner.AudioLevelChanged -= value;
    }

    public VoiceInputAudioCaptureSource(VoiceInputService? inner = null)
    {
        _inner = inner ?? new VoiceInputService();
    }

    public void StartRecording() => _inner.StartRecording();

    public byte[] StopRecording() => _inner.StopRecording();

    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// Real-time Voice Interaction Pipeline:
/// Push-to-Talk capture -> STT transcription -> Local-First AssistantCoordinator -> optional TTS playback,
/// with instant barge-in interruption, explicit execution-profile enforcement, and audit logging.
/// </summary>
public sealed class VoiceAssistantSessionService : IDisposable
{
    private const int MinWavPayloadBytes = 64;

    private readonly AssistantCoordinator _coordinator;
    private readonly AssistantDatabase _db;
    private readonly PolicyEngine _policy;
    private readonly ConfigService _config;
    private readonly IAudioCaptureSource _audioCapture;
    private readonly Func<ISpeechToTextService?> _getStt;
    private Func<ITtsService?> _getTts;
    private readonly Func<IChatService?> _getChat;
    private readonly object _sync = new();

    private CancellationTokenSource? _activeTurnCts;
    private VoiceSessionState _state = VoiceSessionState.Idle;
    private bool _disposed;

    public VoiceSessionState State
    {
        get { lock (_sync) return _state; }
    }

    public bool AutoSpeakReplies { get; set; } = true;
    public string LastTranscript { get; private set; } = "";
    public string LastError { get; private set; } = "";
    public float LatestAudioLevel { get; private set; }

    public event Action<VoiceSessionState>? StateChanged;
    public event Action<float>? AudioLevelChanged;
    public event Action<VoiceTurnResult>? TurnCompleted;

    public VoiceAssistantSessionService(
        AssistantCoordinator coordinator,
        AssistantDatabase db,
        PolicyEngine policy,
        ConfigService config,
        IAudioCaptureSource? audioCapture = null,
        Func<ISpeechToTextService?>? getStt = null,
        Func<ITtsService?>? getTts = null,
        Func<IChatService?>? getChat = null)
    {
        _coordinator = coordinator;
        _db = db;
        _policy = policy;
        _config = config;
        _audioCapture = audioCapture ?? new VoiceInputAudioCaptureSource();
        _getStt = getStt ?? (() => null);
        _getTts = getTts ?? (() => null);
        _getChat = getChat ?? (() => null);

        _audioCapture.AudioLevelChanged += level =>
        {
            LatestAudioLevel = level;
            AudioLevelChanged?.Invoke(level);
        };
    }

    public void AttachTtsProvider(Func<ITtsService?> getTts)
    {
        _getTts = getTts ?? (() => null);
    }

    public async Task SpeakTextIfEnabledAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        var tts = _getTts();
        if (tts is not { IsAvailable: true } || !IsTtsAllowedByExecutionProfile(tts))
            return;
        var speakText = text.Length > 360 ? text[..360] : text;
        try
        {
            await tts.SpeakAsync(speakText).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort speech output
        }
    }

    private bool IsTtsAllowedByExecutionProfile(ITtsService? tts)
    {
        var profile = _config.Config.ResolveExecutionProfile();
        if (_policy.IsCloudEgressAllowed(profile))
            return true;

        // V8.1.1 Round 5 P0-08: Under LocalOnly, block ALL cloud TtsVoiceService providers;
        // permit ONLY strictly loopback LocalTts / GptSovits (or non-network local stubs).
        if (tts is not TtsVoiceService)
            return true;

        var ttsCfg = _config.Config.Tts;
        var provider = (ttsCfg.Provider ?? "").Trim().ToLowerInvariant();
        if (provider == "local_tts")
            return OllamaChatService.IsLoopbackEndpoint(ttsCfg.LocalTtsUrl);
        if (provider == "gptsovits")
            return OllamaChatService.IsLoopbackEndpoint(ttsCfg.GptsovitsUrl);
        return false;
    }

    /// <summary>
    /// Starts push-to-talk listening. Immediately interrupts any active TTS output (barge-in).
    /// </summary>
    public bool StartListening()
    {
        // Barge-in: immediately stop any spoken reply or pending turn
        Interrupt(logAudit: false);
        LastTranscript = "";

        try
        {
            _audioCapture.StartRecording();
            LastError = "";
            SetState(VoiceSessionState.Listening);
            _db.AppendAudit("voice", "listen", "started", "Push-to-talk microphone capture started");
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"Microphone unavailable: {ex.Message}";
            SetState(VoiceSessionState.Error);
            _db.AppendAudit("voice", "listen", "error", LastError);
            return false;
        }
    }

    /// <summary>
    /// Stops recording, transcribes audio via STT, routes through AssistantCoordinator, and optionally speaks reply.
    /// </summary>
    public async Task<VoiceTurnResult> StopListeningAndProcessAsync(
        IChatService? chatOverride = null,
        IReadOnlyList<ChatMessage>? history = null,
        CancellationToken ct = default,
        string? threadId = null,
        bool? forceIncognito = null)
    {
        // V8.1.1 Round 5 P0-04: Clear LastTranscript at turn start so a failed turn can NEVER leak a prior
        // (potentially incognito!) transcript into a subsequent normal thread!
        LastTranscript = "";

        byte[] wav;
        try
        {
            wav = _audioCapture.IsRecording ? _audioCapture.StopRecording() : Array.Empty<byte>();
        }
        catch (Exception ex)
        {
            return FailTurn($"Failed to stop microphone recording: {ex.Message}");
        }

        if (wav.Length < MinWavPayloadBytes)
        {
            LastTranscript = "";
            SetState(VoiceSessionState.Idle);
            return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, "No voice audio captured (clip too short).");
        }

        var linked = CreateLinkedTurnCts(ct);
        var token = linked.Token;

        try
        {
            var stt = _getStt();
            if (stt == null || !stt.IsAvailable)
            {
                return FailTurn("Speech-to-Text provider is not configured. Configure local Backend STT or Whisper/Gemini STT in Settings.");
            }

            // V8.1.1 Round 4 P0-08: Enforce LocalOnly egress policy for ALL non-loopback STT providers.
            // BackendSttService forwards to Python OpenAI Whisper, so ONLY LocalWhisperSttService is local!
            var profile = _config.Config.ResolveExecutionProfile();
            var isLocalStt = stt is LocalWhisperSttService;
            if (!_policy.IsCloudEgressAllowed(profile) && !isLocalStt)
            {
                _db.AppendAudit("policy", "voice_stt_cloud", "denied", "Blocked external/sidecar-cloud STT call under Local-Only profile");
                return FailTurn("[Local-Only Mode] Cloud STT is blocked by your execution profile. Switch to Hybrid/Cloud or configure Local Whisper STT.");
            }

            SetStateIfOwner(linked, VoiceSessionState.Transcribing);
            string? transcript;
            try
            {
                var lang = string.IsNullOrWhiteSpace(_config.Config.VoiceInput.Language)
                    ? "auto"
                    : _config.Config.VoiceInput.Language;
                transcript = await stt.TranscribeAsync(wav, lang).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                SetStateIfOwner(linked, VoiceSessionState.Idle);
                return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, "Voice turn cancelled.");
            }
            catch (Exception ex)
            {
                return FailTurnIfOwner(linked, $"Transcription failed: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(transcript))
            {
                SetStateIfOwner(linked, VoiceSessionState.Idle);
                return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, "Could not recognize speech (empty transcript).");
            }

            return await ExecuteTranscriptPipelineAsync(transcript.Trim(), chatOverride, history, linked, threadId, forceIncognito).ConfigureAwait(false);
        }
        finally
        {
            ReleaseTurnCts(linked);
        }
    }

    /// <summary>
    /// Runs a spoken-style turn from an already-transcribed string (useful for keyboard/voice-sim & local TTS playback).
    /// </summary>
    public async Task<VoiceTurnResult> ProcessTranscriptTurnAsync(
        string transcript,
        IChatService? chatOverride = null,
        IReadOnlyList<ChatMessage>? history = null,
        CancellationToken ct = default,
        string? threadId = null,
        bool? forceIncognito = null)
    {
        LastTranscript = "";
        if (string.IsNullOrWhiteSpace(transcript))
            return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, "Empty transcript.");

        Interrupt(logAudit: false);
        var linked = CreateLinkedTurnCts(ct);
        try
        {
            return await ExecuteTranscriptPipelineAsync(transcript.Trim(), chatOverride, history, linked, threadId, forceIncognito).ConfigureAwait(false);
        }
        finally
        {
            ReleaseTurnCts(linked);
        }
    }

    /// <summary>
    /// Instant barge-in / stop: cancels recording, in-flight reasoning, and active TTS playback immediately.
    /// </summary>
    public void Interrupt(bool logAudit = true)
    {
        CancellationTokenSource? oldCts;
        lock (_sync)
        {
            oldCts = _activeTurnCts;
            _activeTurnCts = null;
        }

        try
        {
            oldCts?.Cancel();
        }
        catch
        {
            // Ignore cancel races
        }

        if (_audioCapture.IsRecording)
        {
            try
            {
                _audioCapture.StopRecording();
            }
            catch
            {
                // Ignore stop errors
            }
        }

        try
        {
            _getTts()?.Stop();
        }
        catch
        {
            // Ignore TTS stop errors
        }

        LastTranscript = "";
        SetState(VoiceSessionState.Idle);
        if (logAudit)
            _db.AppendAudit("voice", "interrupt", "completed", "Voice session interrupted (barge-in/stop)");
    }

    private async Task<VoiceTurnResult> ExecuteTranscriptPipelineAsync(
        string transcript,
        IChatService? chatOverride,
        IReadOnlyList<ChatMessage>? history,
        CancellationTokenSource ownerCts,
        string? threadId = null,
        bool? forceIncognito = null)
    {
        var token = ownerCts.Token;
        var effectiveIncognito = (forceIncognito == true) || _coordinator.IsThreadIncognito(threadId);
        LastTranscript = effectiveIncognito ? "" : transcript;
        SetStateIfOwner(ownerCts, VoiceSessionState.Thinking);

        AssistantTurnResponse response;
        try
        {
            response = await _coordinator.HandleUserInputAsync(
                transcript,
                chatOverride ?? _getChat(),
                history,
                token,
                threadId: threadId,
                forceIncognito: forceIncognito);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            LastTranscript = "";
            SetStateIfOwner(ownerCts, VoiceSessionState.Idle);
            return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, "Voice turn cancelled.");
        }
        catch (Exception ex)
        {
            return FailTurnIfOwner(ownerCts, $"Assistant error: {ex.Message}");
        }

        var spoken = false;
        var tts = _getTts();
        if (AutoSpeakReplies && tts is { IsAvailable: true } && IsTtsAllowedByExecutionProfile(tts) && !string.IsNullOrWhiteSpace(response.ReplyText))
        {
            SetStateIfOwner(ownerCts, VoiceSessionState.Speaking);
            try
            {
                var speakText = response.ReplyText.Length > 360
                    ? response.ReplyText[..360]
                    : response.ReplyText;
                await tts.SpeakAsync(speakText);
                if (!token.IsCancellationRequested)
                    spoken = true;
            }
            catch (OperationCanceledException)
            {
                tts.Stop();
            }
            catch
            {
                // Never fail the text reply just because TTS audio output errored
            }
        }

        SetStateIfOwner(ownerCts, VoiceSessionState.Idle);
        _db.AppendAudit("voice", "turn", "completed", $"spoken={spoken} chars={response.ReplyText.Length}");
        var result = new VoiceTurnResult(
            true,
            transcript,
            response.ReplyText,
            response.Citations,
            spoken,
            LlmSafeReplyText: response.LlmSafeReplyText);
        TurnCompleted?.Invoke(result);
        return result;
    }

    private void SetStateIfOwner(CancellationTokenSource ownerCts, VoiceSessionState next)
    {
        bool changed;
        lock (_sync)
        {
            if (!ReferenceEquals(_activeTurnCts, ownerCts))
                return;
            changed = _state != next;
            _state = next;
        }
        if (changed)
            StateChanged?.Invoke(next);
    }

    private VoiceTurnResult FailTurnIfOwner(CancellationTokenSource ownerCts, string error)
    {
        LastError = error;
        LastTranscript = "";
        SetStateIfOwner(ownerCts, VoiceSessionState.Error);
        _db.AppendAudit("voice", "turn", "error", error);
        return new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, error);
    }

    private CancellationTokenSource CreateLinkedTurnCts(CancellationToken externalCt)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        CancellationTokenSource? previous;
        lock (_sync)
        {
            previous = _activeTurnCts;
            _activeTurnCts = linked;
        }
        try
        {
            previous?.Cancel();
        }
        catch
        {
            // Ignore cancel races
        }
        return linked;
    }

    private void ReleaseTurnCts(CancellationTokenSource cts)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeTurnCts, cts))
                _activeTurnCts = null;
        }
        try
        {
            cts.Dispose();
        }
        catch
        {
            // Ignore disposal races
        }
    }

    private VoiceTurnResult FailTurn(string error)
    {
        LastError = error;
        LastTranscript = "";
        SetState(VoiceSessionState.Error);
        _db.AppendAudit("voice", "turn", "error", error);
        var res = new VoiceTurnResult(false, "", "", Array.Empty<string>(), false, error);
        TurnCompleted?.Invoke(res);
        return res;
    }

    private void SetState(VoiceSessionState next)
    {
        bool changed;
        lock (_sync)
        {
            changed = _state != next;
            _state = next;
        }
        if (changed)
            StateChanged?.Invoke(next);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Interrupt(logAudit: false);
        _audioCapture.Dispose();
    }
}
