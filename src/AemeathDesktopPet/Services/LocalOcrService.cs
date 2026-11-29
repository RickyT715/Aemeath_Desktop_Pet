using System.Diagnostics;
using System.IO;
using System.Text;

namespace AemeathDesktopPet.Services;

public interface ILocalOcrService
{
    Task<string> RecognizeTextAsync(byte[] imageBytes, CancellationToken ct = default);
}

/// <summary>
/// 100% offline local OCR service invoking Windows 10/11 built-in Windows.Media.Ocr.OcrEngine.
/// Zero cloud egress, zero extra native binaries; gracefully returns empty string when
/// Windows OCR language packs are unavailable (e.g. Windows Server CI runners).
/// </summary>
public sealed class WindowsNativeOcrService : ILocalOcrService
{
    private readonly Func<byte[], CancellationToken, Task<string>>? _customExtractor;

    public WindowsNativeOcrService(Func<byte[], CancellationToken, Task<string>>? customExtractor = null)
    {
        _customExtractor = customExtractor;
    }

    public async Task<string> RecognizeTextAsync(byte[] imageBytes, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0)
            return "";

        if (_customExtractor != null)
            return await _customExtractor(imageBytes, ct).ConfigureAwait(false);

        var tempImage = Path.Combine(Path.GetTempPath(), $"aemeath_ocr_{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(tempImage, imageBytes, ct).ConfigureAwait(false);

            // Invoke built-in WinRT Windows.Media.Ocr via Windows PowerShell (zero network, offline only)
            const string script = """
                param([string]$ImgPath)
                $ErrorActionPreference = 'Stop'
                Add-Type -AssemblyName System.Runtime.WindowsRuntime
                $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
                $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType=WindowsRuntime]
                $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
                $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
                function Await-WinRt($op, $resultType) {
                    $task = $asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($op))
                    $task.Wait()
                    return $task.Result
                }
                $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
                if (-not $engine) { exit 0 }
                $file = Await-WinRt ([Windows.Storage.StorageFile]::GetFileFromPathAsync($ImgPath)) ([Windows.Storage.StorageFile])
                $stream = Await-WinRt ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
                $decoder = Await-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                $bitmap = Await-WinRt ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                $result = Await-WinRt ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
                [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
                Write-Output $result.Text
                """;

            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes($"$ImgPath = '{tempImage.Replace("'", "''")}';\n{script}"));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return "";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var outputTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var text = (await outputTask.ConfigureAwait(false)).Trim();
                _ = await errTask.ConfigureAwait(false);
                return proc.ExitCode == 0 ? text : "";
            }
            catch
            {
                try
                { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { }
                return "";
            }
        }
        catch
        {
            return "";
        }
        finally
        {
            if (File.Exists(tempImage))
            {
                try
                { File.Delete(tempImage); }
                catch { }
            }
        }
    }
}
