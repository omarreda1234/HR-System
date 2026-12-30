using HRSystem.Models;
using HRSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using zkemkeeper;

namespace HRSystem.Controllers
{
    [AllowAnonymous]
    [Route("api/[controller]")]
    [ApiController]
    public class DeviceApiController : ControllerBase
    {
        private readonly HRContext _context;
        private readonly IConfiguration _config;
        private readonly ZkAgentService _zkAgentService;

        public DeviceApiController(HRContext context, IConfiguration config, ZkAgentService zkAgentService)
        {
            _context = context;
            _config = config;
            _zkAgentService = zkAgentService;
        }

        private bool IsApiKeyValid()
        {
            var secretKey = _config["ApiSettings:SecretKey"];
            if (string.IsNullOrEmpty(secretKey)) return false;

            if (Request.Headers.TryGetValue("x-api-key", out var headerKey) && headerKey == secretKey)
                return true;

            if (Request.Query.TryGetValue("apiKey", out var queryKey) && queryKey == secretKey)
                return true;

            return false;
        }

        private static bool IsTcpPortOpen(string host, int port, int timeoutMs = 1500)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                var result = client.BeginConnect(host, port, null, null);
                var success = result.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(timeoutMs));
                if (!success) return false;
                client.EndConnect(result);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// قراءة سجل البصمات (الحضور والانصراف)
        /// URL: GET /api/DeviceApi/Attendances
        /// Header: x-api-key: [SecretKey] (أو في الرابط ?apiKey=...)
        /// </summary>
        [HttpGet("Attendances")]
        public async Task<IActionResult> GetAttendances(
            [FromQuery] DateTime? dateFrom = null,
            [FromQuery] DateTime? dateTo = null,
            [FromQuery] string? employeeCode = null,
            [FromQuery] int? branchId = null,
            [FromQuery] int? deviceId = null,
            [FromQuery] int? afterId = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 500)
        {
            if (!IsApiKeyValid())
            {
                return Unauthorized(new { success = false, message = "Invalid or missing API Key. Pass 'x-api-key' header or 'apiKey' query parameter." });
            }

            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 100;
            if (pageSize > 5000) pageSize = 5000;

            _context.Database.SetCommandTimeout(120);

            var query = _context.Attendances.AsNoTracking().AsQueryable();

            if (afterId.HasValue && afterId.Value > 0)
            {
                query = query.Where(a => a.AttendanceId > afterId.Value);
            }
            else if (!dateFrom.HasValue && !dateTo.HasValue)
            {
                // الافتراضي: بصمات اليوم الحالي لسرعة الاستجابة
                var today = DateTime.Now.Date;
                dateFrom = today;
                dateTo = today.AddDays(1).AddTicks(-1);
            }

            if (dateFrom.HasValue)
            {
                query = query.Where(a => a.CheckTime >= dateFrom.Value);
            }

            if (dateTo.HasValue)
            {
                // إذا تم إرسال التاريخ بدون وقت (00:00:00)، نغطي اليوم بالكامل حتى 23:59:59.9999999
                var effectiveTo = dateTo.Value.TimeOfDay == TimeSpan.Zero
                    ? dateTo.Value.Date.AddDays(1).AddTicks(-1)
                    : dateTo.Value;
                query = query.Where(a => a.CheckTime <= effectiveTo);
            }

            if (!string.IsNullOrWhiteSpace(employeeCode))
            {
                var codes = employeeCode
                    .Split(new[] { ',', '،', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(c => c.Trim())
                    .Where(c => !string.IsNullOrEmpty(c))
                    .Distinct()
                    .ToList();

                if (codes.Count == 1)
                {
                    var single = codes[0];
                    query = query.Where(a => a.EmployeeCode == single);
                }
                else if (codes.Count > 1)
                {
                    query = query.Where(a => codes.Contains(a.EmployeeCode));
                }
            }

            if (deviceId.HasValue && deviceId.Value > 0)
            {
                query = query.Where(a => a.DeviceId == deviceId.Value);
            }
            else if (branchId.HasValue && branchId.Value > 0)
            {
                var branchDeviceIds = await _context.FingerDevices
                    .AsNoTracking()
                    .Where(d => d.BranchId == branchId.Value)
                    .Select(d => d.DeviceId)
                    .ToListAsync();

                query = query.Where(a => branchDeviceIds.Contains(a.DeviceId));
            }

            var totalCount = await query.CountAsync();
            var totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);

            var orderedQuery = (afterId.HasValue && afterId.Value > 0)
                ? query.OrderBy(a => a.AttendanceId)
                : query.OrderByDescending(a => a.CheckTime).ThenByDescending(a => a.AttendanceId);

            var items = await orderedQuery
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(a => new
                {
                    attendanceId = a.AttendanceId,
                    employeeCode = a.EmployeeCode,
                    employeeName = a.EmployeeCodeNavigation != null ? a.EmployeeCodeNavigation.SearchName : null,
                    checkTime = a.CheckTime,
                    checkType = a.CheckType,
                    verifyMode = a.VerifyMode,
                    deviceId = a.DeviceId,
                    deviceName = a.Device != null ? a.Device.DeviceName : null,
                    branchId = a.Device != null ? a.Device.BranchId : null,
                    branchName = (a.Device != null && a.Device.Branch != null) ? a.Device.Branch.BranchName : null
                })
                .ToListAsync();

            return Ok(new
            {
                success = true,
                totalCount,
                page,
                pageSize,
                totalPages,
                count = items.Count,
                data = items
            });
        }

        /// <summary>
        /// جلب قائمة الفروع وأجهزة البصمة المتاحة لمعرفة الـ branchId والـ deviceId
        /// URL: GET /api/DeviceApi/Devices
        /// </summary>
        [HttpGet("Devices")]
        public async Task<IActionResult> GetDevices([FromQuery] int? branchId = null)
        {
            if (!IsApiKeyValid())
            {
                return Unauthorized(new { success = false, message = "Invalid or missing API Key." });
            }

            var query = _context.FingerDevices
                .AsNoTracking()
                .Where(d => d.IsActive == true);

            if (branchId.HasValue && branchId.Value > 0)
            {
                query = query.Where(d => d.BranchId == branchId.Value);
            }

            var devices = await query
                .OrderBy(d => d.BranchId)
                .ThenBy(d => d.DeviceId)
                .Select(d => new
                {
                    deviceId = d.DeviceId,
                    deviceName = d.DeviceName,
                    ipAddress = d.Ipaddress,
                    port = d.Port ?? 4370,
                    branchId = d.BranchId,
                    branchName = d.Branch != null ? d.Branch.BranchName : null,
                    branchCode = d.Branch != null ? d.Branch.BranchCode : null,
                    lastSyncTime = d.LastSyncTime
                })
                .ToListAsync();

            return Ok(new
            {
                success = true,
                count = devices.Count,
                data = devices
            });
        }

        /// <summary>
        /// إضافة أو تحديث موظف (كود واسم) على جهاز البصمة مباشرة
        /// URL: POST /api/DeviceApi/AddUser
        /// Header: x-api-key: [SecretKey]
        /// </summary>
        [HttpPost("AddUser")]
        public async Task<IActionResult> AddUser([FromBody] AddDeviceUserRequest request)
        {
            if (!IsApiKeyValid())
            {
                return Unauthorized(new { success = false, message = "Invalid or missing API Key." });
            }

            if (request == null || string.IsNullOrWhiteSpace(request.EmployeeCode) || string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest(new { success = false, message = "employeeCode and name are required." });
            }

            string empCode = request.EmployeeCode.Trim();
            string empName = request.Name.Trim();
            string pwd = request.Password?.Trim() ?? "";
            int privilege = request.Privilege ?? 0; // 0 = Normal User, 3 = Admin
            bool enabled = request.Enabled ?? true;

            // تحديد أجهزة البصمة المستهدفة
            var devicesQuery = _context.FingerDevices.Include(d => d.Branch).Where(d => d.IsActive == true);
            var targetIds = new HashSet<int>();

            if (request.DeviceId.HasValue && request.DeviceId.Value > 0)
                targetIds.Add(request.DeviceId.Value);

            if (request.DeviceIds != null)
            {
                foreach (var id in request.DeviceIds.Where(x => x > 0))
                    targetIds.Add(id);
            }

            if (targetIds.Any())
            {
                devicesQuery = devicesQuery.Where(d => targetIds.Contains(d.DeviceId));
            }
            else if (!string.IsNullOrWhiteSpace(request.DeviceIp))
            {
                var ip = request.DeviceIp.Trim();
                devicesQuery = devicesQuery.Where(d => d.Ipaddress == ip);
            }
            else if (request.BranchId.HasValue && request.BranchId.Value > 0)
            {
                devicesQuery = devicesQuery.Where(d => d.BranchId == request.BranchId.Value);
            }
            else
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Please specify target device(s) using 'deviceId', 'deviceIds', 'deviceIp', or 'branchId'."
                });
            }

            var targetDevices = await devicesQuery.ToListAsync();
            if (!targetDevices.Any())
            {
                return NotFound(new { success = false, message = "No active fingerprint devices matched the given criteria." });
            }

            // حفظ/تحديث الموظف في قاعدة البيانات المركزية
            if (request.SyncToDatabase ?? true)
            {
                try
                {
                    var resolvedBranchId = request.BranchId ?? targetDevices.FirstOrDefault()?.BranchId;
                    var existingEmp = await _context.Employees.FirstOrDefaultAsync(e => e.No == empCode);
                    if (existingEmp == null)
                    {
                        _context.Employees.Add(new Employee
                        {
                            No = empCode,
                            SearchName = empName,
                            BranchId = resolvedBranchId,
                            Disabled = false,
                            UpdatedAt = DateTime.Now
                        });
                    }
                    else
                    {
                        existingEmp.SearchName = empName;
                        if (resolvedBranchId.HasValue && existingEmp.BranchId == null)
                            existingEmp.BranchId = resolvedBranchId;
                        existingEmp.UpdatedAt = DateTime.Now;
                    }
                    await _context.SaveChangesAsync();
                }
                catch { }
            }

            string encodedName = ZKTecoHelper.EncodeForZKTeco(empName);
            int successCount = 0;
            var results = new List<object>();
            var syncedAgents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dev in targetDevices)
            {
                int port = dev.Port ?? 4370;
                if (string.IsNullOrWhiteSpace(dev.Ipaddress) || !IsTcpPortOpen(dev.Ipaddress, port, 1500))
                {
                    results.Add(new
                    {
                        deviceId = dev.DeviceId,
                        deviceName = dev.DeviceName,
                        ipAddress = dev.Ipaddress,
                        success = false,
                        message = "Device is offline or unreachable on network."
                    });
                    continue;
                }

                try
                {
                    CZKEM zk = new CZKEM();
                    if (zk.Connect_Net(dev.Ipaddress, port))
                    {
                        // إذا كان الموظف موجوداً مسبقاً ولم يرسل المستخدم باسورد/صلاحية مخصصة، نحافظ على إعداداته الحالية
                        if (request.Password == null && request.Privilege == null)
                        {
                            if (zk.SSR_GetUserInfo(1, empCode, out _, out var existingPwd, out var existingPriv, out var existingEnabled))
                            {
                                pwd = existingPwd ?? "";
                                privilege = existingPriv;
                                if (request.Enabled == null) enabled = existingEnabled;
                            }
                        }

                        if (zk.SSR_SetUserInfo(1, empCode, encodedName, pwd, privilege, enabled))
                        {
                            zk.RefreshData(1);
                            successCount++;
                            results.Add(new
                            {
                                deviceId = dev.DeviceId,
                                deviceName = dev.DeviceName,
                                ipAddress = dev.Ipaddress,
                                success = true,
                                message = "User added/updated on fingerprint device successfully."
                            });

                            // مزامنة اختيارية مع برنامج ZK بالفرع عبر الـ Agent
                            if (request.SyncToZkAgent ?? true)
                            {
                                try
                                {
                                    var (agIp, agPort, _) = await _zkAgentService.ResolveAgentForDeviceAsync(dev);
                                    if (!string.IsNullOrEmpty(agIp) && syncedAgents.Add($"{agIp}:{agPort}"))
                                    {
                                        await _zkAgentService.AddOrUpdateUserAsync(agIp, agPort, empCode, empName);
                                    }
                                }
                                catch { }
                            }
                        }
                        else
                        {
                            int errCode = 0;
                            zk.GetLastError(ref errCode);
                            results.Add(new
                            {
                                deviceId = dev.DeviceId,
                                deviceName = dev.DeviceName,
                                ipAddress = dev.Ipaddress,
                                success = false,
                                message = $"SSR_SetUserInfo failed (error code: {errCode})."
                            });
                        }
                        zk.Disconnect();
                    }
                    else
                    {
                        int errCode = 0;
                        zk.GetLastError(ref errCode);
                        results.Add(new
                        {
                            deviceId = dev.DeviceId,
                            deviceName = dev.DeviceName,
                            ipAddress = dev.Ipaddress,
                            success = false,
                            message = $"Could not connect to device SDK (error code: {errCode})."
                        });
                    }
                }
                catch (Exception ex)
                {
                    results.Add(new
                    {
                        deviceId = dev.DeviceId,
                        deviceName = dev.DeviceName,
                        ipAddress = dev.Ipaddress,
                        success = false,
                        message = ex.Message
                    });
                }
            }

            return Ok(new
            {
                success = successCount > 0,
                employeeCode = empCode,
                name = empName,
                totalTargetDevices = targetDevices.Count,
                succeededDevices = successCount,
                failedDevices = targetDevices.Count - successCount,
                results
            });
        }

        /// <summary>
        /// سحب البيانات لحظياً من جهاز بصمة محدد إلى قاعدة البيانات
        /// URL: POST /api/DeviceApi/Sync
        /// Header: x-api-key: [SecretKey]
        /// Body (JSON): { "deviceId": 1 }
        /// </summary>
        [HttpPost("Sync")]
        public async Task<IActionResult> Sync([FromBody] SyncRequest request)
        {
            if (!IsApiKeyValid())
            {
                return Unauthorized(new { message = "Invalid or missing API Key" });
            }

            var deviceRecord = await _context.FingerDevices.FindAsync(request.DeviceId);
            if (deviceRecord == null || string.IsNullOrEmpty(deviceRecord.Ipaddress))
            {
                return NotFound(new { message = "Device not found" });
            }

            int port = deviceRecord.Port ?? 4370;
            try
            {
                CZKEM device = new CZKEM();
                if (device.Connect_Net(deviceRecord.Ipaddress, port))
                {
                    int newLogsCount = 0;
                    try { device.SetDeviceTime(1); } catch { }

                    device.EnableDevice(1, false);
                    if (device.ReadGeneralLogData(1))
                    {
                        string enrollNumber = "";
                        int verifyMode = 0, inOutMode = 0, year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0, workCode = 0;

                        var maxValidDate = DateTime.Now.AddDays(1);
                        var lastDbPunch = await _context.Attendances
                            .Where(a => a.DeviceId == request.DeviceId && a.CheckTime <= maxValidDate)
                            .MaxAsync(a => (DateTime?)a.CheckTime);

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

                        var employees = await _context.Employees.AsNoTracking().Select(e => e.No).ToListAsync();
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

                        var existingKeys = await _context.Attendances
                            .Where(a => a.DeviceId == request.DeviceId && a.CheckTime >= fetchStart)
                            .Select(a => a.EmployeeCode + "|" + a.CheckTime.Ticks)
                            .ToListAsync();
                        var existingSet = new HashSet<string>(existingKeys);

                        while (device.SSR_GetGeneralLogData(1, out enrollNumber, out verifyMode, out inOutMode,
                               out year, out month, out day, out hour, out minute, out second, ref workCode))
                        {
                            enrollNumber = enrollNumber.Trim();
                            DateTime logDate;
                            try { logDate = new DateTime(year, month, day, hour, minute, second); } catch { continue; }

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

                                var newEmp = new Employee
                                {
                                    No = enrollNumber,
                                    SearchName = empName,
                                    BranchId = deviceRecord.BranchId,
                                    Disabled = false,
                                    UpdatedAt = DateTime.Now
                                };

                                _context.Employees.Add(newEmp);
                                employeeMap[enrollNumber] = enrollNumber;
                                exactEmployeeCode = enrollNumber;
                            }

                            var key = exactEmployeeCode + "|" + logDate.Ticks;
                            if (existingSet.Contains(key)) continue;

                            _context.Attendances.Add(new Attendance
                            {
                                EmployeeCode = exactEmployeeCode,
                                CheckTime = logDate,
                                CheckType = inOutMode == 0 ? "In" : "Out",
                                DeviceId = request.DeviceId,
                                VerifyMode = verifyMode
                            });
                            existingSet.Add(key);
                            newLogsCount++;
                        }

                        if (newLogsCount > 0)
                        {
                            await _context.SaveChangesAsync();
                        }
                        deviceRecord.LastSyncTime = DateTime.Now;
                        await _context.SaveChangesAsync();
                    }
                    device.EnableDevice(1, true);
                    device.Disconnect();
                    return Ok(new { success = true, newLogs = newLogsCount, message = $"Synced {newLogsCount} logs." });
                }
                return BadRequest(new { message = "Could not connect to device" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }
    }

    public class SyncRequest
    {
        public int DeviceId { get; set; }
    }

    public class AddDeviceUserRequest
    {
        public string EmployeeCode { get; set; } = "";
        public string Name { get; set; } = "";
        public int? BranchId { get; set; }
        public int? DeviceId { get; set; }
        public List<int>? DeviceIds { get; set; }
        public string? DeviceIp { get; set; }
        public string? Password { get; set; }
        public int? Privilege { get; set; }
        public bool? Enabled { get; set; }
        public bool? SyncToDatabase { get; set; }
        public bool? SyncToZkAgent { get; set; }
    }
}
