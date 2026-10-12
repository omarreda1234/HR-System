using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace HRSystem.Services
{
    [StructLayout(LayoutKind.Sequential)]
    public class NETRESOURCE
    {
        public int dwScope = 2;
        public int dwType = 1;
        public int dwDisplayType = 3;
        public int dwUsage = 1;
        public string? lpLocalName = null;
        public string? lpRemoteName;
        public string? lpComment = null;
        public string? lpProvider = null;
    }

    public class DiagnosticStep
    {
        public string Title { get; set; } = "";
        public bool Passed { get; set; }
        public string Details { get; set; } = "";
        public string Recommendation { get; set; } = "";
    }

    public class ZkDiagnosticResult
    {
        public bool Success { get; set; }
        public string TargetPath { get; set; } = "";
        public string ExtractedIp { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<DiagnosticStep> Steps { get; set; } = new();
    }

    public class ZkUserInfoItem
    {
        public long UserId { get; set; }
        public string BadgeNumber { get; set; } = "";
        public string Name { get; set; } = "";
        public string? CardNo { get; set; }
    }

    public class ZkAccessDbService
    {
        private readonly ILogger<ZkAccessDbService> _logger;

        [DllImport("mpr.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern int WNetAddConnection2(NETRESOURCE lpNetResource, string? lpPassword, string? lpUsername, int dwFlags);

        [DllImport("mpr.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern int WNetCancelConnection2(string lpName, int dwFlags, bool fForce);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LogonUser(
            string lpszUsername,
            string lpszDomain,
            string lpszPassword,
            int dwLogonType,
            int dwLogonProvider,
            out SafeAccessTokenHandle phToken);

        private const int LOGON32_LOGON_NEW_CREDENTIALS = 9;
        private const int LOGON32_PROVIDER_DEFAULT = 0;

        public ZkAccessDbService(ILogger<ZkAccessDbService> logger)
        {
            _logger = logger;
        }

        public async Task<T> ExecuteWithNetworkCredentialsAsync<T>(string path, string? username, string? password, Func<Task<T>> action)
        {
            if (string.IsNullOrWhiteSpace(username) || !path.StartsWith(@"\\"))
            {
                return await action();
            }

            var ipMatch = Regex.Match(path, @"^\\\\([^\\]+)");
            string domain = ipMatch.Success ? ipMatch.Groups[1].Value : "";
            string cleanUser = username;
            if (cleanUser.Contains('\\'))
            {
                var parts = cleanUser.Split('\\', 2);
                domain = parts[0];
                cleanUser = parts[1];
            }

            SafeAccessTokenHandle token;
            bool ok = LogonUser(cleanUser, domain, password ?? "", LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_DEFAULT, out token);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                _logger.LogWarning("LogonUser failed with Win32 error {Err} for {User}@{Domain}", err, cleanUser, domain);
                await AuthenticateNetworkShareAsync(path, username, password);
                return await action();
            }

            using (token)
            {
                return await WindowsIdentity.RunImpersonatedAsync(token, action);
            }
        }

        private string BuildConnectionString(string mdbPath, bool ace = false)
        {
            if (ace)
                return $@"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={mdbPath};Persist Security Info=False;";
            return $@"Provider=Microsoft.Jet.OLEDB.4.0;Data Source={mdbPath};Persist Security Info=False;";
        }

        public async Task<(bool success, string message)> AuthenticateNetworkShareAsync(string path, string? username, string? password)
        {
            if (string.IsNullOrWhiteSpace(username) || !path.StartsWith(@"\\")) 
                return (false, "لم يتم تحديد اسم المستخدم");

            var ipMatch = Regex.Match(path, @"^\\\\([^\\]+)");
            string domain = ipMatch.Success ? ipMatch.Groups[1].Value : "";
            string cleanUser = username;
            if (cleanUser.Contains('\\'))
            {
                var parts = cleanUser.Split('\\', 2);
                domain = parts[0];
                cleanUser = parts[1];
            }

            // 1. Try Win32 LogonUser with LOGON32_LOGON_NEW_CREDENTIALS (The ultimate service logon)
            SafeAccessTokenHandle token;
            bool ok = LogonUser(cleanUser, domain, password ?? "", LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_DEFAULT, out token);
            if (ok)
            {
                using (token)
                {
                    bool canAccess = false;
                    try
                    {
                        canAccess = WindowsIdentity.RunImpersonated(token, () =>
                        {
                            var matchRoot = Regex.Match(path, @"^(\\\\[^\\]+\\[^\\]+)");
                            string root = matchRoot.Success ? matchRoot.Groups[1].Value : path;
                            return File.Exists(path) || Directory.Exists(root);
                        });
                    }
                    catch { }

                    if (canAccess)
                    {
                        _logger.LogInformation("LogonUser authentication succeeded for {Path} with user {User}", path, username);
                        return (true, $"تم تسجيل الدخول والتحقق من المسار بنجاح باسم ({cleanUser}).");
                    }
                }
            }

            var match = Regex.Match(path, @"^(\\\\[^\\]+\\[^\\]+)");
            string shareRoot = match.Success ? match.Groups[1].Value : path;
            string ipOrHost = domain;

            try
            {
                // 2. Try Win32 API WNetAddConnection2
                var nr = new NETRESOURCE { lpRemoteName = shareRoot };
                
                // Clear any prior stale connection to prevent error 1219
                try { WNetCancelConnection2(shareRoot, 0, true); } catch { }

                int ret = WNetAddConnection2(nr, password, username, 0);
                if (ret == 0)
                {
                    _logger.LogInformation("WNetAddConnection2 succeeded for {Share} with user {User}", shareRoot, username);
                    return (true, "تم تسجيل الدخول بنجاح عبر بروتوكول ويندوز.");
                }

                // If error 1326 (logon failure) and username doesn't have a slash, try with machine name prefix
                if (ret == 1326 && !username.Contains('\\') && !string.IsNullOrEmpty(ipOrHost))
                {
                    string machineUser = $"{ipOrHost}\\{username}";
                    ret = WNetAddConnection2(nr, password, machineUser, 0);
                    if (ret == 0)
                    {
                        return (true, $"تم تسجيل الدخول بنجاح باسم ({machineUser}).");
                    }
                }

                // 2. Fallback to 'net use' process
                try
                {
                    var psiDel = new ProcessStartInfo("net", $"use \"{shareRoot}\" /delete /y")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using var pDel = Process.Start(psiDel);
                    if (pDel != null) await pDel.WaitForExitAsync();
                }
                catch { }

                var psi = new ProcessStartInfo("net", $"use \"{shareRoot}\" \"{password}\" /user:\"{username}\" /persistent:no")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    string err = await proc.StandardError.ReadToEndAsync();
                    await proc.WaitForExitAsync();
                    if (proc.ExitCode == 0)
                    {
                        return (true, "تم تسجيل الدخول بنجاح.");
                    }

                    // Fallback: If username doesn't have domain and failed, try with IP\username
                    if (!username.Contains('\\') && !string.IsNullOrEmpty(ipOrHost))
                    {
                        try
                        {
                            var psiFallback = new ProcessStartInfo("net", $"use \"{shareRoot}\" \"{password}\" /user:\"{ipOrHost}\\{username}\" /persistent:no")
                            {
                                CreateNoWindow = true,
                                UseShellExecute = false,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true
                            };
                            using var procFallback = Process.Start(psiFallback);
                            if (procFallback != null)
                            {
                                await procFallback.WaitForExitAsync();
                                if (procFallback.ExitCode == 0)
                                {
                                    return (true, $"تم تسجيل الدخول بنجاح باسم ({ipOrHost}\\{username}).");
                                }
                            }
                        }
                        catch { }
                    }

                    if (!string.IsNullOrWhiteSpace(err))
                    {
                        return (false, $"فشل تسجيل الدخول ببيانات الاعتماد: {err.Trim()}");
                    }
                }

                return (false, $"فشل تسجيل الدخول لجهاز الفرع (كود الخطأ: {ret}). تأكد من صحة اسم المستخدم وكلمة المرور.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to authenticate network share {Path}", path);
                return (false, $"خطأ أثناء تسجيل الدخول: {ex.Message}");
            }
        }

        public async Task<ZkDiagnosticResult> DiagnoseConnectionAsync(string rawPath, string? username = null, string? password = null)
        {
            var result = new ZkDiagnosticResult();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                result.Success = false;
                result.Summary = "لم يتم إدخال مسار للفحص.";
                return result;
            }

            string cleanPath = rawPath.Trim();
            result.TargetPath = cleanPath;

            // 1. Check Format (UNC vs Local)
            var stepFormat = new DiagnosticStep { Title = "فحص صيغة المسار" };
            if (!cleanPath.StartsWith(@"\\"))
            {
                stepFormat.Passed = false;
                stepFormat.Details = $"المسار المدخل يبدو كمسار محلي: '{cleanPath}'.";
                stepFormat.Recommendation = @"السيرفر لا يمكنه فتح مسار محلي C:\ الخاص بجهاز كمبيوتر آخر. يجب كتابة المسار بصيغة مسار شبكة يبدأ بـ \\ مثل: \\172.16.9.60\ZKTeco\att2000.mdb";
                result.Steps.Add(stepFormat);
                result.Success = false;
                result.Summary = "صيغة المسار غير صحيحة (يجب أن يبدأ بـ \\)";
                return result;
            }
            else
            {
                stepFormat.Passed = true;
                stepFormat.Details = "صيغة مسار الشبكة UNC صحيحة تبدأ بـ \\\\";
                result.Steps.Add(stepFormat);
            }

            // Extract IP or Hostname
            var match = Regex.Match(cleanPath, @"^\\\\([^\\]+)");
            string ipOrHost = match.Success ? match.Groups[1].Value : "";
            result.ExtractedIp = ipOrHost;

            // 2. Check PC Reachability (Port 3389 / Port 445)
            var stepHost = new DiagnosticStep { Title = $"الوصول لجهاز الكمبيوتر بالفرع ({ipOrHost})" };
            var taskRdp = CheckTcpPortAsync(ipOrHost, 3389, 1500);
            var taskSmb = CheckTcpPortAsync(ipOrHost, 445, 1500);
            await Task.WhenAll(taskRdp, taskSmb);
            bool rdpOpen = taskRdp.Result;
            bool smbOpen = taskSmb.Result;

            if (rdpOpen || smbOpen)
            {
                stepHost.Passed = true;
                stepHost.Details = $"جهاز الفرع متصل بنجاح على الشبكة (RDP: {(rdpOpen ? "مفتوح" : "مغلق")} - SMB: {(smbOpen ? "مفتوح" : "مغلق")}).";
            }
            else
            {
                stepHost.Passed = false;
                stepHost.Details = $"تعذر الوصول لجهاز الكمبيوتر ({ipOrHost}) على الشبكة.";
                stepHost.Recommendation = "تأكد من أن جهاز الكمبيوتر بالفرع مفتوح ومتصل بالـ VPN ولا يوجد انقطاع في الإنترنت هناك.";
            }
            result.Steps.Add(stepHost);

            // 3. Check SMB File Sharing Port (445)
            var stepSmb = new DiagnosticStep { Title = "منفذ مشاركة الملفات (Port 445 - SMB)" };
            if (smbOpen)
            {
                stepSmb.Passed = true;
                stepSmb.Details = "منفذ مشاركة الملفات 445 مفتوح في جدار الحماية (Firewall) وجاهز لنقل البيانات.";
            }
            else
            {
                stepSmb.Passed = false;
                stepSmb.Details = "منفذ مشاركة الملفات 445 مغلق أو محجوب في جدار الحماية (Windows Defender Firewall) بجهاز الفرع.";
                stepSmb.Recommendation = "قم بفتح PowerShell كمسؤول (Run as Administrator) على جهاز الفرع ونفذ الأمر:\n" +
                                          "netsh advfirewall firewall add rule name=\"SMB_Share_445\" dir=in action=allow protocol=TCP localport=445";
            }
            result.Steps.Add(stepSmb);

            // 4. Windows Authentication (if username/password provided)
            var stepAuth = new DiagnosticStep { Title = "تسجيل الدخول ومصادقة ويندوز (Windows Authentication)" };
            if (!string.IsNullOrWhiteSpace(username))
            {
                var (authSuccess, authMsg) = await AuthenticateNetworkShareAsync(cleanPath, username, password);
                if (authSuccess)
                {
                    stepAuth.Passed = true;
                    stepAuth.Details = $"تمت المصادقة وتسجيل الدخول لجهاز الفرع بنجاح باستخدام الحساب ({username})!";
                    result.Steps.Add(stepAuth);
                }
                else
                {
                    stepAuth.Passed = false;
                    stepAuth.Details = authMsg;
                    string rec = "تأكد من صحة اسم المستخدم وكلمة المرور الخاصة بويندوز جهاز الفرع.";
                    if (username.Equals("eman05", StringComparison.OrdinalIgnoreCase))
                    {
                        rec = "تنبيه: الحساب الصحيح لهذا الفرع هو (eman06) وليس (eman05). يرجى كتابة eman06 بدلاً من eman05.";
                    }
                    else if (authMsg.Contains("86") || authMsg.Contains("1326") || authMsg.Contains("password is not correct"))
                    {
                        rec = "خطأ في بيانات الدخول (System error 86 / 1326). تأكد من اسم المستخدم الدقيق لجهاز الويندوز وكلمة المرور وحالة الأحرف (Caps Lock).";
                    }
                    stepAuth.Recommendation = rec;
                    result.Steps.Add(stepAuth);
                    result.Success = false;
                    result.Summary = "فشل تسجيل الدخول لجهاز الفرع ببيانات الاعتماد المدخلة.";
                    return result;
                }
            }
            else
            {
                stepAuth.Passed = true;
                stepAuth.Details = "تم الاتصال المباشر (المشاركة العامة بدون باسورد).";
                result.Steps.Add(stepAuth);
            }

            // 5, 6, 7: File check, Database read, and Folder write permission
            // MUST run under impersonated network credentials for LocalSystem service
            await ExecuteWithNetworkCredentialsAsync(cleanPath, username, password, async () =>
            {
                // 5. Check File Existence
                var stepFile = new DiagnosticStep { Title = "الوصول لملف قاعدة البيانات (att2000.mdb)" };
                bool fileExists = false;
                string? accessError = null;

                try
                {
                    if (File.Exists(cleanPath))
                    {
                        fileExists = true;
                    }
                    else
                    {
                        var dir = Path.GetDirectoryName(cleanPath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.GetFiles(dir);
                        }
                    }
                }
                catch (Exception ex)
                {
                    accessError = ex.Message;
                }

                if (fileExists)
                {
                    stepFile.Passed = true;
                    stepFile.Details = "تم العثور على ملف قاعدة بيانات ZKTeco بنجاح وقراءته عبر مسار الشير.";
                    result.Steps.Add(stepFile);
                }
                else if (!string.IsNullOrEmpty(accessError) && (accessError.Contains("password", StringComparison.OrdinalIgnoreCase) || accessError.Contains("denied", StringComparison.OrdinalIgnoreCase) || accessError.Contains("logon", StringComparison.OrdinalIgnoreCase)))
                {
                    stepFile.Passed = false;
                    stepFile.Details = "تم رفض الوصول: جهاز الفرع يطلب اسم مستخدم وكلمة مرور لويندوز (Password-Protected Sharing) أو صلاحيات الحساب غير كافية.";
                    stepFile.Recommendation = "أدخل اسم المستخدم وكلمة المرور لجهاز الفرع في الخانات الظاهرة بالأعلى واضغط (فحص وتشغيل الاتصال).";
                    result.Steps.Add(stepFile);
                    result.Success = false;
                    result.Summary = "تم رفض الوصول: يرجى كتابة اسم المستخدم وكلمة المرور الخاصة بويندوز جهاز الفرع.";
                    return false;
                }
                else
                {
                    stepFile.Passed = false;
                    stepFile.Details = string.IsNullOrEmpty(accessError) 
                        ? $"الملف غير موجود في المسار المحدد: {cleanPath}" 
                        : $"تعذر قراءة المسار: {accessError}";
                    stepFile.Recommendation = "تأكد من اسم الشير واسم الملف (مثلاً تأكد أن مجلد ZKTeco معمول له Share باسم ZKTeco، وأن اسم الملف att2000.mdb داخل المجلد).";
                    result.Steps.Add(stepFile);
                }

                // 6. Check OleDb Jet 4.0 / ACE Connection
                if (fileExists)
                {
                    var stepDb = new DiagnosticStep { Title = "قراءة بيانات ZKTeco (OLEDB Jet 4.0 / ACE)" };
                    string? tempFile = null;
                    OleDbConnection? conn = null;
                    try
                    {
                        try
                        {
                            // 1. Try opening directly over network SMB (super fast, no full file copy)
                            try
                            {
                                conn = new OleDbConnection(BuildConnectionString(cleanPath));
                                conn.Open();
                            }
                            catch
                            {
                                conn?.Dispose();
                                conn = new OleDbConnection(BuildConnectionString(cleanPath, ace: true));
                                conn.Open();
                            }
                        }
                        catch
                        {
                            // 2. If direct open over network fails, fallback to copying locally to temp
                            conn?.Dispose();
                            conn = null;
                            if (cleanPath.StartsWith(@"\\"))
                            {
                                tempFile = Path.Combine(Path.GetTempPath(), $"diag_{Guid.NewGuid():N}.mdb");
                                using (var src = new FileStream(cleanPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                using (var dst = new FileStream(tempFile, FileMode.Create, FileAccess.Write))
                                {
                                    src.CopyTo(dst);
                                }
                                try
                                {
                                    conn = new OleDbConnection(BuildConnectionString(tempFile));
                                    conn.Open();
                                }
                                catch
                                {
                                    conn?.Dispose();
                                    conn = new OleDbConnection(BuildConnectionString(tempFile, ace: true));
                                    conn.Open();
                                }
                            }
                        }

                        if (conn == null) throw new Exception("تعذر فتح قاعدة البيانات بالمسار المباشر أو النسخة المؤقتة.");

                        using (conn)
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = "SELECT COUNT(*) FROM USERINFO";
                            var count = cmd.ExecuteScalar();

                            stepDb.Passed = true;
                            stepDb.Details = $"الاتصال بقاعدة بيانات ZKTeco وقراءتها ناجح بنسبة 100%! عدد الموظفين المسجلين حالياً: {count}";
                            result.Steps.Add(stepDb);

                            result.Success = true;
                            result.Summary = $"تم الاتصال بنجاح بقاعدة بيانات ZKTeco! عدد الموظفين المسجلين: {count}";
                        }
                    }
                    catch (Exception ex)
                    {
                        stepDb.Passed = false;
                        stepDb.Details = $"فشل فتح ملف الأكسيس: {ex.Message}";
                        stepDb.Recommendation = "تأكد من عدم وجود كلمة مرور لقاعدة بيانات Access أو أن الملف غير تالف.";
                        result.Steps.Add(stepDb);
                    }
                    finally
                    {
                        if (tempFile != null && File.Exists(tempFile))
                        {
                            try { File.Delete(tempFile); } catch { }
                        }
                    }

                    // 7. Check Folder Write Permission
                    var stepWrite = new DiagnosticStep { Title = "صلاحية الكتابة والتعديل (Write Permission)" };
                    try
                    {
                        string folder = Path.GetDirectoryName(cleanPath) ?? cleanPath;
                        string testWriteFile = Path.Combine(folder, $"zk_perm_test_{Guid.NewGuid():N}.tmp");
                        await File.WriteAllTextAsync(testWriteFile, "test");
                        File.Delete(testWriteFile);
                        stepWrite.Passed = true;
                        stepWrite.Details = "صلاحية الكتابة مفعلة بالكامل! يمكنك إضافة وتعديل الموظفين مباشرة لقاعدة بيانات ZK من السيستم.";
                    }
                    catch (Exception ex)
                    {
                        stepWrite.Passed = false;
                        stepWrite.Details = $"صلاحية القراءة تعمل بنجاح (يمكن استعراض الموظفين)، ولكن صلاحية الكتابة مغلقة على مجلد الفرع ZKTeco.\nالسبب: {ex.Message}";
                        stepWrite.Recommendation = "إذا كنت ترغب بإضافة موظفين من السيستم لقاعدة بيانات ZKTeco:\n" +
                                                   "1. على جهاز الفرع، كليك يمين على مجلد ZKTeco -> Properties -> تبويب Security -> أضف Everyone وفعّل Modify.\n" +
                                                   "2. من تبويب Sharing -> Advanced Sharing -> Permissions تأكد من تفعيل Change أو Full Control.";
                    }
                    result.Steps.Add(stepWrite);
                }

                return true;
            });

            if (!result.Success)
            {
                result.Summary = "فشل في أحد خطوات الاتصال (يرجى مراجعة تفاصيل التقرير أدناه).";
            }
            return result;
        }

        private async Task<bool> CheckTcpPortAsync(string host, int port, int timeoutMs)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            using var client = new TcpClient();
            try
            {
                var task = client.ConnectAsync(host, port);
                var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
                return completed == task && client.Connected;
            }
            catch
            {
                return false;
            }
        }

        public async Task<(bool success, string message)> TestConnectionAsync(string mdbPath, string? username = null, string? password = null)
        {
            var diag = await DiagnoseConnectionAsync(mdbPath, username, password);
            return (diag.Success, diag.Summary);
        }

        public async Task<(bool success, string message, List<ZkUserInfoItem> users)> GetUsersWithStatusAsync(string mdbPath, string? search = null, int limit = 100, string? username = null, string? password = null)
        {
            var list = new List<ZkUserInfoItem>();
            if (string.IsNullOrWhiteSpace(mdbPath)) 
                return (false, "مسار قاعدة البيانات غير محدد", list);

            return await ExecuteWithNetworkCredentialsAsync(mdbPath, username, password, async () =>
            {
                if (!File.Exists(mdbPath))
                {
                    return (false, $"تعذر الوصول لملف قاعدة البيانات:\n{mdbPath}", list);
                }

                string? tempFile = null;
                try
                {
                    OleDbConnection? conn = null;
                    try
                    {
                        // 1. Try opening directly over network SMB (super fast)
                        try
                        {
                            conn = new OleDbConnection(BuildConnectionString(mdbPath));
                            conn.Open();
                        }
                        catch
                        {
                            conn?.Dispose();
                            conn = new OleDbConnection(BuildConnectionString(mdbPath, ace: true));
                            conn.Open();
                        }
                    }
                    catch
                    {
                        // 2. Fallback to copying locally
                        conn?.Dispose();
                        conn = null;
                        if (mdbPath.StartsWith(@"\\"))
                        {
                            tempFile = Path.Combine(Path.GetTempPath(), $"zk_{Guid.NewGuid():N}.mdb");
                            using (var src = new FileStream(mdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var dst = new FileStream(tempFile, FileMode.Create, FileAccess.Write))
                            {
                                src.CopyTo(dst);
                            }
                            try
                            {
                                conn = new OleDbConnection(BuildConnectionString(tempFile));
                                conn.Open();
                            }
                            catch
                            {
                                conn?.Dispose();
                                conn = new OleDbConnection(BuildConnectionString(tempFile, ace: true));
                                conn.Open();
                            }
                        }
                    }

                    if (conn == null) throw new Exception("تعذر الاتصال بملف قاعدة بيانات ZKTeco.");

                    using (conn)
                    {
                        using var cmd = conn.CreateCommand();
                        string query = "SELECT TOP " + limit + " USERID, Badgenumber, Name, CardNo FROM USERINFO";
                        if (!string.IsNullOrWhiteSpace(search))
                        {
                            query += " WHERE Badgenumber LIKE @s OR Name LIKE @s";
                            cmd.Parameters.AddWithValue("@s", "%" + search.Trim() + "%");
                        }
                        query += " ORDER BY USERID DESC";
                        cmd.CommandText = query;

                        using var reader = await cmd.ExecuteReaderAsync();
                        while (await reader.ReadAsync())
                        {
                            list.Add(new ZkUserInfoItem
                            {
                                UserId = Convert.ToInt64(reader["USERID"]),
                                BadgeNumber = reader["Badgenumber"]?.ToString() ?? "",
                                Name = reader["Name"]?.ToString() ?? "",
                                CardNo = reader["CardNo"]?.ToString()
                            });
                        }
                    }

                    return (true, $"تم جلب {list.Count} موظف بنجاح", list);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to load users from ZK Access DB {Path}", mdbPath);
                    return (false, $"خطأ أثناء قراءة قاعدة البيانات: {ex.Message}", list);
                }
                finally
                {
                    if (tempFile != null && File.Exists(tempFile))
                    {
                        try { File.Delete(tempFile); } catch { }
                    }
                }
            });
        }

        public async Task<List<ZkUserInfoItem>> GetUsersAsync(string mdbPath, string? search = null, int limit = 100, string? username = null, string? password = null)
        {
            var res = await GetUsersWithStatusAsync(mdbPath, search, limit, username, password);
            return res.users;
        }

        public async Task<(bool success, string message)> AddOrUpdateUserInAccessDbAsync(
            string mdbPath, 
            string userCode, 
            string userName, 
            string? deviceIp = null,
            string? username = null,
            string? password = null)
        {
            if (string.IsNullOrWhiteSpace(mdbPath))
            {
                return (false, "مسار قاعدة بيانات ZKTeco غير محدد لهذا الفرع.");
            }

            mdbPath = mdbPath.Trim();

            return await ExecuteWithNetworkCredentialsAsync(mdbPath, username, password, async () =>
            {
                if (!File.Exists(mdbPath))
                {
                    return (false, $"تعذر الوصول لملف قاعدة بيانات ZKTeco بالفرع:\n{mdbPath}");
                }

            try
            {
                OleDbConnection? conn = null;
                try
                {
                    conn = new OleDbConnection(BuildConnectionString(mdbPath));
                    await conn.OpenAsync();
                }
                catch
                {
                    conn?.Dispose();
                    conn = new OleDbConnection(BuildConnectionString(mdbPath, ace: true));
                    await conn.OpenAsync();
                }

                using (conn)
                {
                    // 1. Check if user already exists
                using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT USERID, Name FROM USERINFO WHERE Badgenumber = @badge";
                checkCmd.Parameters.AddWithValue("@badge", userCode);

                object? existingUserIdObj = null;
                using (var reader = await checkCmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        existingUserIdObj = reader["USERID"];
                    }
                }

                long userId;
                if (existingUserIdObj != null)
                {
                    userId = Convert.ToInt64(existingUserIdObj);

                    using var updateCmd = conn.CreateCommand();
                    updateCmd.CommandText = "UPDATE USERINFO SET Name = @name WHERE USERID = @uid";
                    updateCmd.Parameters.AddWithValue("@name", userName);
                    updateCmd.Parameters.AddWithValue("@uid", userId);
                    await updateCmd.ExecuteNonQueryAsync();
                }
                else
                {
                    using var insertCmd = conn.CreateCommand();
                    insertCmd.CommandText = @"INSERT INTO USERINFO (Badgenumber, Name, DEFAULTDEPTID, PRIVILEGE, InheritDeptSch, InheritDeptSchClass, AutoSchPlan) 
                                             VALUES (@badge, @name, 1, 0, 1, 1, 1)";
                    insertCmd.Parameters.AddWithValue("@badge", userCode);
                    insertCmd.Parameters.AddWithValue("@name", userName);
                    await insertCmd.ExecuteNonQueryAsync();

                    using var idCmd = conn.CreateCommand();
                    idCmd.CommandText = "SELECT @@IDENTITY";
                    var idResult = await idCmd.ExecuteScalarAsync();
                    userId = Convert.ToInt64(idResult);
                }

                // 2. Link to machine in UsersMachines if machine is defined in Access DB
                if (!string.IsNullOrEmpty(deviceIp))
                {
                    try
                    {
                        using var machCmd = conn.CreateCommand();
                        machCmd.CommandText = "SELECT ID FROM Machines WHERE IP = @ip";
                        machCmd.Parameters.AddWithValue("@ip", deviceIp.Trim());
                        var machIdObj = await machCmd.ExecuteScalarAsync();

                        if (machIdObj != null)
                        {
                            int machId = Convert.ToInt32(machIdObj);

                            using var checkUmCmd = conn.CreateCommand();
                            checkUmCmd.CommandText = "SELECT COUNT(*) FROM UsersMachines WHERE USERID = @uid AND DEVICEID = @did";
                            checkUmCmd.Parameters.AddWithValue("@uid", userId);
                            checkUmCmd.Parameters.AddWithValue("@did", machId);
                            int count = Convert.ToInt32(await checkUmCmd.ExecuteScalarAsync());

                            if (count == 0)
                            {
                                using var insUmCmd = conn.CreateCommand();
                                insUmCmd.CommandText = "INSERT INTO UsersMachines (USERID, DEVICEID) VALUES (@uid, @did)";
                                insUmCmd.Parameters.AddWithValue("@uid", userId);
                                insUmCmd.Parameters.AddWithValue("@did", machId);
                                await insUmCmd.ExecuteNonQueryAsync();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not link user {UserId} in UsersMachines for IP {Ip}", userId, deviceIp);
                    }
                }

                // 3. Add to UserUpdates if table exists
                try
                {
                    using var updCmd = conn.CreateCommand();
                    updCmd.CommandText = "INSERT INTO UserUpdates (BadgeNumber) VALUES (@badge)";
                    updCmd.Parameters.AddWithValue("@badge", userCode);
                    await updCmd.ExecuteNonQueryAsync();
                }
                catch
                {
                    // Ignore if UserUpdates not present in this Access file
                }

                    return (true, $"تمت إضافة وتحديث الموظف '{userName}' (كود: {userCode}) بنجاح في قاعدة بيانات برنامج ZKTeco (Access)!");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error writing to ZKTeco Access DB at {Path}", mdbPath);
                string extra = "";
                if (ex.Message.Contains("lock", StringComparison.OrdinalIgnoreCase) || 
                    ex.Message.Contains("permission", StringComparison.OrdinalIgnoreCase) || 
                    ex.Message.Contains("exclusive", StringComparison.OrdinalIgnoreCase) || 
                    ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase) || 
                    ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase))
                {
                    extra = "\nتنبيه: تأكد من تفعيل صلاحية الكتابة (Modify / Full Control) في تبويب Security و Sharing لمجلد ZKTeco بجهاز الفرع.";
                }
                return (false, $"خطأ أثناء الكتابة في قاعدة بيانات ZKTeco: {ex.Message}{extra}");
            }
            });
        }
    }
}
