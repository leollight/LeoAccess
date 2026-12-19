namespace LeoAccess.Backend.Services;

public sealed record StorageStatus(
    string Root,
    long TotalBytes,
    long FreeBytes,
    double FreePercent,
    string Status,
    int WarningFreePercent,
    int CriticalFreePercent);

/// <summary>
/// Reports free space for the volume that hosts the backend content root. Thresholds are
/// configurable so an operator can raise them above the production defaults before a disk fills.
/// </summary>
public sealed class StorageStatusService
{
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;

    public StorageStatusService(IHostEnvironment environment, IConfiguration configuration)
    {
        _environment = environment;
        _configuration = configuration;
    }

    public StorageStatus GetStatus()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_environment.ContentRootPath))
            ?? Path.DirectorySeparatorChar.ToString();
        var warning = Math.Clamp(_configuration.GetValue("Storage:WarningFreePercent", 15), 1, 99);
        var critical = Math.Clamp(_configuration.GetValue("Storage:CriticalFreePercent", 5), 1, warning - 1);

        try
        {
            var drive = new DriveInfo(root);
            var total = Math.Max(1, drive.TotalSize);
            var free = Math.Max(0, drive.AvailableFreeSpace);
            var percent = free * 100.0 / total;
            var status = percent <= critical ? "critical" : percent <= warning ? "warning" : "ok";
            return new StorageStatus(root, total, free, percent, status, warning, critical);
        }
        catch (Exception)
        {
            return new StorageStatus(root, 0, 0, 0, "unknown", warning, critical);
        }
    }
}

/// <summary>
/// Periodic disk-pressure logger. Emits a warning at the configured threshold and an error at
/// the critical threshold so log/alert pipelines see capacity pressure before writes fail.
/// </summary>
public sealed class StorageMonitorService : BackgroundService
{
    private readonly StorageStatusService _storage;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StorageMonitorService> _logger;

    public StorageMonitorService(
        StorageStatusService storage,
        IConfiguration configuration,
        ILogger<StorageMonitorService> logger)
    {
        _storage = storage;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(
            Math.Clamp(_configuration.GetValue("Storage:MonitorIntervalMinutes", 15), 1, 1440));
        while (!stoppingToken.IsCancellationRequested)
        {
            var status = _storage.GetStatus();
            var message =
                $"Storage {status.Root}: {status.FreeBytes / (1024.0 * 1024 * 1024):F1} GB free ({status.FreePercent:F1}%), status={status.Status}, thresholds={status.WarningFreePercent}%/{status.CriticalFreePercent}%.";
            if (status.Status == "critical")
                _logger.LogError("{Message}", message);
            else if (status.Status == "warning")
                _logger.LogWarning("{Message}", message);
            else
                _logger.LogInformation("{Message}", message);

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
