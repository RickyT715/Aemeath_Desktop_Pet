using System.IO;
using NAudio.Wave;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Microphone recording service using NAudio.
/// Records 16kHz/16bit/mono WAV suitable for speech-to-text APIs.
/// </summary>
public class VoiceInputService : IDisposable
{
    private readonly object _audioLock = new();
    private WaveInEvent? _waveIn;
    private MemoryStream? _buffer;
    private WaveFileWriter? _writer;
    private bool _isRecording;

    private static readonly WaveFormat RecordFormat = new(16000, 16, 1); // 16kHz, 16-bit, mono

    public bool IsRecording
    {
        get { lock (_audioLock) return _isRecording; }
    }

    public event Action<bool>? RecordingStateChanged;
    public event Action<float>? AudioLevelChanged;

    public void StartRecording()
    {
        lock (_audioLock)
        {
            if (_isRecording)
                return;

            _buffer = new MemoryStream();
            _waveIn = new WaveInEvent
            {
                WaveFormat = RecordFormat,
                BufferMilliseconds = 100
            };

            _writer = new WaveFileWriter(_buffer, RecordFormat);

            _waveIn.DataAvailable += OnDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;

            _waveIn.StartRecording();
            _isRecording = true;
        }
        RecordingStateChanged?.Invoke(true);
    }

    /// <summary>
    /// Stops recording and returns the WAV bytes.
    /// </summary>
    public byte[] StopRecording()
    {
        byte[] result;
        WaveInEvent? waveIn;
        lock (_audioLock)
        {
            if (!_isRecording || _waveIn == null)
                return [];

            waveIn = _waveIn;
            _waveIn = null;
            _isRecording = false;
        }

        try
        {
            waveIn.StopRecording();
        }
        catch
        {
            // Ignore device stop errors
        }
        waveIn.Dispose();

        lock (_audioLock)
        {
            _writer?.Flush();
            result = _buffer?.ToArray() ?? [];

            _writer?.Dispose();
            _writer = null;
            _buffer?.Dispose();
            _buffer = null;
        }

        RecordingStateChanged?.Invoke(false);
        return result;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_audioLock)
        {
            if (!_isRecording || _writer == null)
                return;
            _writer.Write(e.Buffer, 0, e.BytesRecorded);
        }

        // Calculate audio level (RMS of 16-bit samples)
        float max = 0;
        for (int i = 0; i < e.BytesRecorded - 1; i += 2)
        {
            short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
            float abs = Math.Abs(sample / 32768f);
            if (abs > max)
                max = abs;
        }
        AudioLevelChanged?.Invoke(max);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Already handled in StopRecording
    }

    public void Dispose()
    {
        if (IsRecording)
            StopRecording();
        lock (_audioLock)
        {
            _waveIn?.Dispose();
            _waveIn = null;
            _writer?.Dispose();
            _writer = null;
            _buffer?.Dispose();
            _buffer = null;
        }
        GC.SuppressFinalize(this);
    }
}
