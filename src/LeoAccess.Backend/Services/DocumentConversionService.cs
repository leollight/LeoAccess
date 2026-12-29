using System.Diagnostics;
using System.Text;

namespace LeoAccess.Backend.Services;

/// <summary>Raised when the bounded document-conversion queue is full.</summary>
public sealed class DocumentConversionBusyException : Exception
{
    public DocumentConversionBusyException(string message) : base(message) { }
}

/// <summary>
/// Converts DOC, DOCX, and PDF uploads into a macro-free DOCX document before the invitation
/// document service injects the LEO ACCESS launcher. LibreOffice is used only as a local,
/// headless converter; uploaded macros are never executed.
/// </summary>
public sealed class DocumentConversionService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<DocumentConversionService> _logger;
    private readonly SemaphoreSlim _conversionGate;
    private readonly TimeSpan _queueTimeout;

    public DocumentConversionService(
        IConfiguration configuration,
        ILogger<DocumentConversionService> logger)
    {
        _configuration = configuration;
        _logger = logger;
        var maxConcurrent = Math.Clamp(
            configuration.GetValue("Documents:MaxConcurrentConversions", 2), 1, 8);
        _conversionGate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _queueTimeout = TimeSpan.FromSeconds(
            Math.Clamp(configuration.GetValue("Documents:ConversionQueueTimeoutSeconds", 30), 1, 300));
    }

    private async Task<IDisposable> AcquireConversionSlotAsync(CancellationToken cancellationToken)
    {
        if (await _conversionGate.WaitAsync(_queueTimeout, cancellationToken).ConfigureAwait(false))
            return new ConversionSlot(_conversionGate);

        throw new DocumentConversionBusyException(
            "Document conversion is busy. Try again in a few moments.");
    }

    private sealed class ConversionSlot(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public string ConvertedExtension => ".docx";

    public bool IsAvailable =>
        !string.IsNullOrWhiteSpace(ResolveSofficePath());

    public string AvailabilityMessage => IsAvailable
        ? "DOC, DOCX, and PDF conversion is available."
        : "LibreOffice is not installed on the server; DOC and PDF uploads cannot be converted.";

    public async Task<(byte[]? Docx, string? Error)> ConvertToDocxAsync(
        byte[] input,
        string originalFileName,
        CancellationToken cancellationToken)
    {
        if (input.Length == 0)
            return (null, "The uploaded document is empty.");

        var extension = Path.GetExtension(originalFileName).ToLowerInvariant();
        if (extension == ".docx")
        {
            return IsValidZip(input)
                ? (input, null)
                : (null, "The uploaded DOCX file is not a valid Office Open XML document.");
        }

        if (extension is not (".doc" or ".pdf"))
            return (null, "Upload a DOC, DOCX, or PDF document.");

        var soffice = ResolveSofficePath();
        if (string.IsNullOrWhiteSpace(soffice))
            return (null, "LibreOffice is not installed on this server, so DOC and PDF uploads cannot be converted. Upload a DOCX file or paste the content instead.");

        using var conversionSlot = await AcquireConversionSlotAsync(cancellationToken);
        var tempRoot = Path.Combine(Path.GetTempPath(), "leoaccess-docconvert", Guid.NewGuid().ToString("N"));
        var inputDir = Path.Combine(tempRoot, "input");
        var outputDir = Path.Combine(tempRoot, "output");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);

        var safeName = Path.GetFileName(originalFileName);
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "document" + extension;
        var inputPath = Path.Combine(inputDir, safeName);
        await File.WriteAllBytesAsync(inputPath, input, cancellationToken);

        try
        {
            // LibreOffice opens PDF as a Draw document and cannot export that directly to DOCX.
            // Extract the text with layout first, then let Writer build a genuine DOCX. This keeps
            // the textual content and tables; complex PDF artwork is documented as a limitation.
            if (extension == ".pdf")
            {
                var pdftotext = ResolveExecutable("pdftotext");
                if (string.IsNullOrWhiteSpace(pdftotext))
                    return (null, "PDF conversion requires poppler-utils (pdftotext) on the server.");

                var textPath = Path.Combine(inputDir, "pdf-content.txt");
                var textInfo = new ProcessStartInfo
                {
                    FileName = pdftotext,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = tempRoot
                };
                textInfo.ArgumentList.Add("-layout");
                textInfo.ArgumentList.Add(inputPath);
                textInfo.ArgumentList.Add(textPath);
                using (var textProcess = Process.Start(textInfo))
                {
                    if (textProcess is null)
                        return (null, "PDF text extraction could not be started.");
                    // Drain both pipes while the process runs; otherwise a full 4 KB pipe
                    // buffer can deadlock the converter before it reaches WaitForExit.
                    var textStdout = textProcess.StandardOutput.ReadToEndAsync(cancellationToken);
                    var textStderr = textProcess.StandardError.ReadToEndAsync(cancellationToken);
                    using var textTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    textTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                    try
                    {
                        await textProcess.WaitForExitAsync(textTimeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        try { textProcess.Kill(entireProcessTree: true); } catch { }
                        return (null, "PDF text extraction timed out.");
                    }

                    await Task.WhenAll(textStdout, textStderr);
                }

                if (!File.Exists(textPath) || new FileInfo(textPath).Length == 0)
                    return (null, "The PDF did not contain extractable text. Upload a DOCX or paste the content instead.");
                inputPath = textPath;
                safeName = "pdf-content.txt";
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = soffice,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tempRoot
            };
            startInfo.Environment["HOME"] = tempRoot;
            startInfo.Environment["TMPDIR"] = tempRoot;
            startInfo.ArgumentList.Add("--headless");
            startInfo.ArgumentList.Add("--norestore");
            startInfo.ArgumentList.Add("--nolockcheck");
            startInfo.ArgumentList.Add("--nofirststartwizard");
            startInfo.ArgumentList.Add("-env:UserInstallation=file://" + Path.Combine(tempRoot, "profile").Replace('\\', '/'));
            startInfo.ArgumentList.Add("--convert-to");
            startInfo.ArgumentList.Add("docx:MS Word 2007 XML");
            startInfo.ArgumentList.Add("--outdir");
            startInfo.ArgumentList.Add(outputDir);
            startInfo.ArgumentList.Add(inputPath);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("LibreOffice could not be started.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (null, "Document conversion timed out.");
            }

            var output = Directory.EnumerateFiles(outputDir, "*.docx", SearchOption.TopDirectoryOnly)
                .FirstOrDefault();
            if (output is null)
            {
                var stderr = (await stderrTask).Trim();
                var stdout = (await stdoutTask).Trim();
                _logger.LogWarning(
                    "LibreOffice conversion produced no DOCX for {File}. Exit={ExitCode}. Stdout={Stdout}. Stderr={Stderr}",
                    originalFileName,
                    process.ExitCode,
                    stdout,
                    stderr);
                return (null, "The document could not be converted to DOCX. Check that it opens normally and try again.");
            }

            var bytes = await File.ReadAllBytesAsync(output, cancellationToken);
            return IsValidZip(bytes)
                ? (bytes, null)
                : (null, "The converted document is not a valid DOCX file.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Document conversion failed for {File}.", originalFileName);
            return (null, "The document could not be converted safely. Try another file or paste the content.");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Renders the generated invitation document (DOCM/DOCX) to PDF for the in-app preview.
    /// LibreOffice is used as a headless renderer; the original document bytes and the
    /// downloaded DOCM remain the authoritative source.
    /// </summary>
    public async Task<(byte[]? Pdf, string? Error)> ConvertToPdfAsync(
        byte[] input,
        string originalFileName,
        CancellationToken cancellationToken)
    {
        if (input.Length == 0)
            return (null, "The generated document is empty.");

        var extension = Path.GetExtension(originalFileName).ToLowerInvariant();
        if (extension == ".pdf")
            return (input, null);

        var soffice = ResolveSofficePath();
        if (string.IsNullOrWhiteSpace(soffice))
            return (null, "LibreOffice is not installed on this server, so document previews are unavailable.");

        using var conversionSlot = await AcquireConversionSlotAsync(cancellationToken);
        var tempRoot = Path.Combine(Path.GetTempPath(), "leoaccess-docpreview", Guid.NewGuid().ToString("N"));
        var inputDir = Path.Combine(tempRoot, "input");
        var outputDir = Path.Combine(tempRoot, "output");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);
        var safeName = Path.GetFileName(originalFileName);
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "invitation.docm";
        var inputPath = Path.Combine(inputDir, safeName);
        await File.WriteAllBytesAsync(inputPath, input, cancellationToken);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = soffice,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tempRoot
            };
            startInfo.Environment["HOME"] = tempRoot;
            startInfo.Environment["TMPDIR"] = tempRoot;
            startInfo.ArgumentList.Add("--headless");
            startInfo.ArgumentList.Add("--norestore");
            startInfo.ArgumentList.Add("--nolockcheck");
            startInfo.ArgumentList.Add("--nofirststartwizard");
            startInfo.ArgumentList.Add("-env:UserInstallation=file://" + Path.Combine(tempRoot, "profile").Replace('\\', '/'));
            startInfo.ArgumentList.Add("--convert-to");
            startInfo.ArgumentList.Add("pdf");
            startInfo.ArgumentList.Add("--outdir");
            startInfo.ArgumentList.Add(outputDir);
            startInfo.ArgumentList.Add(inputPath);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("LibreOffice could not be started.");
            // Drain output before waiting to avoid the classic redirected-pipe deadlock.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (null, "Document preview rendering timed out.");
            }

            await Task.WhenAll(stdoutTask, stderrTask);
            var output = Directory.EnumerateFiles(outputDir, "*.pdf", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (output is null)
                return (null, "The document preview could not be rendered.");

            const long maxPreviewBytes = 64L * 1024 * 1024;
            if (new FileInfo(output).Length > maxPreviewBytes)
                return (null, "The rendered document preview exceeds the 64 MB limit.");
            return (await File.ReadAllBytesAsync(output, cancellationToken), null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Document preview rendering failed for {File}.", originalFileName);
            return (null, "The document preview could not be rendered.");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string? ResolveExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private string? ResolveSofficePath()
    {
        var configured = _configuration["DocumentConversion:SofficePath"]
            ?? Environment.GetEnvironmentVariable("SOFFICE_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        foreach (var candidate in new[] { "/usr/bin/soffice", "/usr/bin/libreoffice", "/opt/libreoffice/program/soffice" })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "soffice", "soffice.exe", "libreoffice" })
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static bool IsValidZip(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B;
}
