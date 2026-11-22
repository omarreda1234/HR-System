using System.Runtime.InteropServices;
using HRSystem.Models;
using Microsoft.EntityFrameworkCore;
using zkemkeeper;

namespace HRSystem.Services
{
    public class AttendanceService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<AttendanceService> _logger;
        private readonly IConfiguration _config;

        public static DateTime? LastAutoSyncTime { get; private set; }
        public static int LastSyncedDeviceCount { get; private set; }
        public static int TotalActiveDeviceCount { get; private set; }
        public static string LastSyncStatus { get; private set; } = "لم يبدأ بعد";

        // إعدادات ديناميكية يتحكم بها المستخدمون ومدير النظام
        public static int IntervalMinutes { get; set; } = 15;
        public static bool IsAutoSyncEnabled { get; set; } = true;
        public static volatile bool TriggerImmediateSyncRequested = false;
        private static bool _initialized = false;
        private static readonly object _initLock = new();

        public static void EnsureInitialized(IConfiguration config, string? contentRoot = null)
        {
            if (_initialized) return;
            lock (_initLock)
            {
                if (_initialized) return;
                try
                {
                    var baseDir = contentRoot ?? AppDomain.CurrentDomain.BaseDirectory;
                    var settingsPath = Path.Combine(baseDir, "sync_settings.json");
                    if (File.Exists(settingsPath))
                    {
                        var text = File.ReadAllText(settingsPath);
                        using var doc = System.Text.Json.JsonDocument.Parse(text);
                        if (doc.RootElement.TryGetProperty("IntervalMinutes", out var intProp))
                        {
                            IntervalMinutes = Math.Max(1, intProp.GetInt32());
                        }
                        if (doc.RootElement.TryGetProperty("IsAutoSyncEnabled", out var enProp))
                        {
                            IsAutoSyncEnabled = enProp.GetBoolean();
                        }
                    }
                    else
                    {
                        IntervalMinutes = config.GetValue<int>("AttendanceSync:IntervalMinutes", 15);
                    }
                }
                catch
                {
                    IntervalMinutes = config.GetValue<int>("AttendanceSync:IntervalMinutes", 15);
                }
                _initialized = true;
            }
        }

        public static void UpdateSettings(int intervalMinutes, bool isEnabled, string? contentRoot = null)
        {
            IntervalMinutes = Math.Max(1, intervalMinutes);
            IsAutoSyncEnabled = isEnabled;
            try
            {
                var baseDir = contentRoot ?? AppDomain.CurrentDomain.BaseDirectory;
                var settingsPath = Path.Combine(baseDir, "sync_settings.json");
                var json = System.Text.Json.JsonSerializer.Serialize(new
                {
                    IntervalMinutes = IntervalMinutes,
                    IsAutoSyncEnabled = IsAutoSyncEnabled
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(settingsPath, json);
            }
            catch { }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int FailCount, DateTime NextAttempt)> _deviceBackoff = new();

        public AttendanceService(IServiceProvider serviceProvider, ILogger<AttendanceService> logger, IConfiguration config)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _config = config;
            EnsureInitialized(config);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("ZKTeco Attendance Background Service started.");
            EnsureInitialized(_config);

            // الانتظار لمدة 5 ثوانٍ عند بدء تشغيل السيرفر للتأكد من جاهزية قاعدة البيانات والتطبيق
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                if (!IsAutoSyncEnabled && !TriggerImmediateSyncRequested)
                {
                    LastSyncStatus = "السحب التلقائي متوقف مؤقتاً";
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                    }
                    catch (TaskCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                TriggerImmediateSyncRequested = false;

                // فترة التكرار المحددة من قبل المستخدم
                int intervalMinutes = IntervalMinutes;
                if (intervalMinutes < 1) intervalMinutes = 15;

                int timeoutSeconds = _config.GetValue<int>("AttendanceSync:TimeoutSeconds", 2);
                if (timeoutSeconds < 1) timeoutSeconds = 2;

                try
                {
                    _logger.LogInformation("Starting ZKTeco Attendance auto-sync loop (Interval: {Minutes} min)...", intervalMinutes);
                    LastSyncStatus = "جاري بدء السحب...";

                    var activeDevices = new List<(int DeviceId, string DeviceName)>();
                    using (var initScope = _serviceProvider.CreateScope())
                    {
                        var context = initScope.ServiceProvider.GetRequiredService<HRContext>();
                        var devs = await context.FingerDevices
                            .AsNoTracking()
                            .Where(d => d.IsActive == true && !string.IsNullOrEmpty(d.Ipaddress))
                            .Select(d => new { d.DeviceId, d.DeviceName })
                            .ToListAsync(stoppingToken);

                        foreach (var d in devs)
                        {
                            activeDevices.Add((d.DeviceId, d.DeviceName ?? $"جهاز {d.DeviceId}"));
                        }
                    }

                    TotalActiveDeviceCount = activeDevices.Count;
                    int successfulSyncs = 0;
                    int processedIndex = 0;

                    foreach (var dev in activeDevices)
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        // فحص العزل المؤقت للأجهزة المتعطلة (Circuit Breaker)
                        if (_deviceBackoff.TryGetValue(dev.DeviceId, out var backoff) && DateTime.Now < backoff.NextAttempt)
                        {
                            _logger.LogDebug("Device {DeviceId} ({Name}) is in temporary backoff until {Time}. Skipping for this cycle.",
                                dev.DeviceId, dev.DeviceName, backoff.NextAttempt);
                            continue;
                        }

                        processedIndex++;
                        LastSyncStatus = $"جاري سحب ({processedIndex}/{activeDevices.Count}) {dev.DeviceName}...";

                        try
                        {
                            bool success = await SyncSingleDeviceAsync(dev.DeviceId, timeoutSeconds, stoppingToken);
                            if (success)
                            {
                                _deviceBackoff.TryRemove(dev.DeviceId, out _);
                                successfulSyncs++;
                                LastSyncedDeviceCount = successfulSyncs;
                                LastAutoSyncTime = DateTime.Now;
                            }
                            else
                            {
                                _deviceBackoff.AddOrUpdate(dev.DeviceId,
                                    _ => (1, DateTime.Now.AddMinutes(2)),
                                    (_, old) =>
                                    {
                                        int nextCount = old.FailCount + 1;
                                        // إذا تكرر الفشل لمرتين متتاليتين، نؤجل المحاولة لمدة 30 دقيقة لحماية الخدمة من التجميد أو استنزاف الموارد
                                        var nextTime = nextCount >= 2 ? DateTime.Now.AddMinutes(30) : DateTime.Now.AddMinutes(2);
                                        return (nextCount, nextTime);
                                    });
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error occurred while syncing device ID {DeviceId} ({Name})", dev.DeviceId, dev.DeviceName);
                        }
                    }

                    LastAutoSyncTime = DateTime.Now;
                    LastSyncedDeviceCount = successfulSyncs;
                    LastSyncStatus = $"تم بنجاح ({successfulSyncs} من {activeDevices.Count} أجهزة)";
                    _logger.LogInformation("ZKTeco Attendance auto-sync finished. Synced {Count}/{Total} devices.", successfulSyncs, activeDevices.Count);
                }
                catch (Exception ex)
                {
                    LastSyncStatus = "خطأ في دورة السحب: " + ex.Message;
                    _logger.LogError(ex, "Error in ZKTeco Attendance synchronization loop");
                }

                // انتظار تفاعلي للدورة القادمة يستجيب فوراً لتغيير الوقت أو الإيقاف أو السحب اليدوي
                DateTime nextRun = DateTime.Now.AddMinutes(IntervalMinutes);
                while (DateTime.Now < nextRun && !stoppingToken.IsCancellationRequested)
                {
                    if (TriggerImmediateSyncRequested) break;
                    if (!IsAutoSyncEnabled) break;
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    }
                    catch (TaskCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private async Task<bool> SyncSingleDeviceAsync(int deviceId, int timeoutSeconds, CancellationToken stoppingToken)
        {
            var syncLock = DeviceSyncLock.GetLock(deviceId);
            // إذا كان الجهاز قيد السحب يدوياً أو مشغولاً حالياً، نتخطاه دون تعليق
            if (!await syncLock.WaitAsync(0, stoppingToken))
            {
                _logger.LogDebug("Device {DeviceId} is currently busy with another operation. Skipping.", deviceId);
                return false;
            }

            int maxDeviceTimeoutSeconds = _config.GetValue<int>("AttendanceSync:DeviceMaxTimeoutSeconds", 20);
            if (maxDeviceTimeoutSeconds < 5) maxDeviceTimeoutSeconds = 20;

            using var devCts = new CancellationTokenSource(TimeSpan.FromSeconds(maxDeviceTimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, devCts.Token);

            try
            {
                var syncTask = Task.Run(async () =>
                {
                    return await SyncSingleDeviceCoreAsync(deviceId, timeoutSeconds, linkedCts.Token);
                }, linkedCts.Token);

                var completedTask = await Task.WhenAny(syncTask, Task.Delay(TimeSpan.FromSeconds(maxDeviceTimeoutSeconds), stoppingToken));

                if (completedTask == syncTask)
                {
                    return await syncTask;
                }
                else
                {
                    _logger.LogWarning("Device {DeviceId} sync TIMED OUT after {Sec}s. Force skipping device to protect background service.",
                        deviceId, maxDeviceTimeoutSeconds);

                    // تنبيه فائق الأهمية: لا تقم أبداً باستدعاء Marshal.ReleaseComObject أو Disconnect من هذا الثريد على كائن COM يعمل في ثريد آخر!
                    // استدعاء ReleaseComObject عبر الثريدات أثناء تنفيذ ReadGeneralLogData يؤدي فوراً إلى Access Violation (0xc0000005) ينهي عملية dotnet.exe بالكامل.
                    // ثريد المعالجة (syncTask) سيقوم بتنظيف الكائن بأمان في بلوك finally الخاص به عند خروجه.

                    // إعادة ضبط القفل لهذا الجهاز حتى لا يظل معلقاً
                    DeviceSyncLock.ResetLock(deviceId);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in device {DeviceId} sync wrapper", deviceId);
                return false;
            }
            finally
            {
                try { syncLock.Release(); } catch { }
            }
        }

        private async Task<bool> SyncSingleDeviceCoreAsync(int deviceId, int timeoutSeconds, CancellationToken stoppingToken)
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<HRContext>();

            var deviceRecord = await context.FingerDevices.FindAsync(new object[] { deviceId }, stoppingToken);
            if (deviceRecord == null || string.IsNullOrEmpty(deviceRecord.Ipaddress))
            {
                return false;
            }

            int port = deviceRecord.Port ?? 4370;

            // فحص سريع مسبق (Pre-flight TCP Check) بمهلة قصيرة لتجنب تجميد الكود عند انقطاع اتصال الفرع
            bool isReachable = await IsPortReachableAsync(deviceRecord.Ipaddress, port, timeoutSeconds * 1000);
            if (!isReachable)
            {
                _logger.LogDebug("Device {DeviceId} ({Name}) at {Ip}:{Port} is unreachable. Skipped.",
                    deviceId, deviceRecord.DeviceName, deviceRecord.Ipaddress, port);
                return false;
            }

            // مهلة وجيزة بعد إغلاق فحص المنفذ لتهيئة بطاقة شبكة الجهاز
            try { await Task.Delay(50, stoppingToken); } catch { return false; }

            CZKEM? device = null;
            try
            {
                device = new CZKEM();

                if (!device.Connect_Net(deviceRecord.Ipaddress, port))
                {
                    return false;
                }

                // مزامنة ساعة جهاز البصمة تلقائياً مع توقيت السيرفر لمنع أي انحراف زمني
                try { device.SetDeviceTime(1); } catch { }

                device.EnableDevice(1, false);

                if (device.ReadGeneralLogData(1))
                {
                    string enrollNumber = "";
                    int verifyMode = 0, inOutMode = 0, year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0, workCode = 0;
                    int newLogsCount = 0;

                    // السحب الذكي (Smart Watermark): الانطلاق من تاريخ أحدث بصمة مسجلة فعلياً في قاعدة البيانات
                    // لضمان سحب كافة البصمات حتى لو انقطع الفرع أياماً أو أسابيع
                    var maxValidDate = DateTime.Now.AddDays(1);
                    var lastDbPunch = await context.Attendances
                        .Where(a => a.DeviceId == deviceId && a.CheckTime <= maxValidDate)
                        .MaxAsync(a => (DateTime?)a.CheckTime, stoppingToken);

                    DateTime fetchStart;
                    if (lastDbPunch.HasValue)
                    {
                        fetchStart = lastDbPunch.Value.AddDays(-3);
                    }
                    else if (deviceRecord.LastSyncTime.HasValue && deviceRecord.LastSyncTime.Value <= maxValidDate)
                    {
                        fetchStart = deviceRecord.LastSyncTime.Value.AddDays(-7);
                    }
                    else
                    {
                        fetchStart = new DateTime(1900, 1, 1);
                    }

                    // كاش الموظفين المتاحين مع دعم مطابقة الأكواد المرنة (بدون أصفار بادئة)
                    var employees = await context.Employees.AsNoTracking().Select(e => e.No).ToListAsync(stoppingToken);
                    var employeeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var empNo in employees)
                    {
                        var trimmed = empNo.Trim();
                        if (!employeeMap.ContainsKey(trimmed))
                            employeeMap[trimmed] = empNo;

                        var normalized = trimmed.TrimStart('0');
                        if (!string.IsNullOrEmpty(normalized) && !employeeMap.ContainsKey(normalized))
                            employeeMap[normalized] = empNo;
                    }

                    // تحضير الـ Keys المسجلة مسبقاً لمنع التكرار
                    var existingKeys = await context.Attendances
                        .Where(a => a.DeviceId == deviceId && a.CheckTime >= fetchStart)
                        .Select(a => a.EmployeeCode + "|" + a.CheckTime.Ticks)
                        .ToListAsync(stoppingToken);
                    var existingSet = new HashSet<string>(existingKeys);

                    while (device.SSR_GetGeneralLogData(1, out enrollNumber, out verifyMode, out inOutMode,
                           out year, out month, out day, out hour, out minute, out second, ref workCode))
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        enrollNumber = enrollNumber.Trim();
                        if (string.IsNullOrEmpty(enrollNumber)) continue;

                        DateTime logDate;
                        try { logDate = new DateTime(year, month, day, hour, minute, second); } catch { continue; }

                        if (logDate > maxValidDate) continue;
                        if (logDate <= fetchStart) continue;

                        string? exactEmployeeCode = null;
                        if (employeeMap.TryGetValue(enrollNumber, out var code))
                        {
                            exactEmployeeCode = code;
                        }
                        else if (employeeMap.TryGetValue(enrollNumber.TrimStart('0'), out var code2))
                        {
                            exactEmployeeCode = code2;
                        }

                        if (exactEmployeeCode == null)
                        {
                            string empName = "";
                            string password = "";
                            int privilege = 0;
                            bool enabled = false;
                            if (device.SSR_GetUserInfo(1, enrollNumber, out empName, out password, out privilege, out enabled) && !string.IsNullOrEmpty(empName))
                            {
                                empName = empName.Trim('\0', ' ', '\r', '\n');
                                empName = ZKTecoHelper.DecodeFromZKTeco(empName);
                            }

                            if (string.IsNullOrEmpty(empName))
                            {
                                empName = "موظف غير مسجل " + enrollNumber;
                            }

                            string safeCode = enrollNumber.Length > 20 ? enrollNumber.Substring(0, 20) : enrollNumber;
                            string safeName = empName.Length > 100 ? empName.Substring(0, 100) : empName;

                            // التحقق من عدم وجوده مسبقاً قبل الإضافة
                            if (!await context.Employees.AnyAsync(e => e.No == safeCode, stoppingToken))
                            {
                                var newEmp = new Employee
                                {
                                    No = safeCode,
                                    SearchName = safeName,
                                    BranchId = deviceRecord.BranchId,
                                    Disabled = false,
                                    UpdatedAt = DateTime.Now
                                };

                                context.Employees.Add(newEmp);
                            }

                            employeeMap[enrollNumber] = safeCode;
                            exactEmployeeCode = safeCode;
                        }

                        var key = exactEmployeeCode + "|" + logDate.Ticks;
                        if (existingSet.Contains(key)) continue;

                        context.Attendances.Add(new Attendance
                        {
                            EmployeeCode = exactEmployeeCode,
                            CheckTime = logDate,
                            CheckType = inOutMode == 0 ? "In" : "Out",
                            DeviceId = deviceId,
                            VerifyMode = verifyMode
                        });
                        existingSet.Add(key);
                        newLogsCount++;
                    }

                    if (newLogsCount > 0)
                    {
                        await context.SaveChangesAsync(stoppingToken);
                    }

                    // تحديث وقت آخر مزامنة للجهاز
                    deviceRecord.LastSyncTime = DateTime.Now;
                    await context.SaveChangesAsync(stoppingToken);

                    _logger.LogInformation("Device {DeviceId} ({Name}): Synced {NewLogs} new records successfully.",
                        deviceId, deviceRecord.DeviceName, newLogsCount);
                }
                else
                {
                    // في حال فشل قراءة السجلات، لا نحدث LastSyncTime حتى لا تسقط أي بصمات مستقبلاً
                    int errCode = 0;
                    device.GetLastError(ref errCode);
                    _logger.LogWarning("Device {DeviceId} ({Name}): Failed to read log data (ZK Error: {Err}). LastSyncTime not advanced.",
                        deviceId, deviceRecord.DeviceName, errCode);
                }

                device.EnableDevice(1, true);
                return true;
            }
            finally
            {
                if (device != null)
                {
                    try { device.Disconnect(); } catch { }
                    try { Marshal.ReleaseComObject(device); } catch { }
                }
            }
        }

        private static async Task<bool> IsPortReachableAsync(string ip, int port, int timeoutMs)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                var connectTask = client.ConnectAsync(ip, port);
                var delayTask = Task.Delay(timeoutMs);

                var completedTask = await Task.WhenAny(connectTask, delayTask);
                if (completedTask == connectTask && client.Connected)
                {
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }
}