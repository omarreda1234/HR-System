using HRSystem.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace HRSystem.Services
{
    public class SessionLogMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IServiceScopeFactory _scopeFactory;
        private static readonly ConcurrentDictionary<string, string> _computerNameCache = new();

        public SessionLogMiddleware(RequestDelegate next, IServiceScopeFactory scopeFactory)
        {
            _next = next;
            _scopeFactory = scopeFactory;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // Execute the next middleware / controller action immediately
            await _next(context);

            // Log only authenticated users to keep the logs extremely clean and relevant
            if (context.User.Identity?.IsAuthenticated == true)
            {
                var request = context.Request;
                string path = request.Path.ToString().ToLower();

                // Skip static assets, APIs, and high-frequency AJAX background requests to prevent DB bloat
                if (!path.Contains("/lib/") && !path.Contains("/css/") && !path.Contains("/js/") &&
                    !path.Contains("/getdevicestats") && !path.Contains("/index?") &&
                    !path.Contains("favicon.ico") && !path.Contains("/api/"))
                {
                    string email = context.User.Identity.Name ?? "Unknown User";
                    string ipAddress = context.Connection.RemoteIpAddress?.ToString() ?? "Unknown IP";
                    if (ipAddress == "::1") ipAddress = "127.0.0.1";

                    string userAgent = request.Headers["User-Agent"].ToString();
                    string deviceDetails = ParseUserAgent(userAgent);
                    string actionAccessed = $"{request.Method} {request.Path}";

                    // Execute logging asynchronously in background so HTTP response and multiple tabs are NEVER blocked!
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            string computerName = "Unknown";
                            if (!string.IsNullOrEmpty(ipAddress) && ipAddress != "127.0.0.1")
                            {
                                if (_computerNameCache.TryGetValue(ipAddress, out var cachedName))
                                {
                                    computerName = cachedName;
                                }
                                else
                                {
                                    try
                                    {
                                        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                                        var dnsTask = Dns.GetHostEntryAsync(ipAddress);
                                        if (await Task.WhenAny(dnsTask, Task.Delay(400, cts.Token)) == dnsTask)
                                        {
                                            computerName = (await dnsTask).HostName;
                                        }
                                        else
                                        {
                                            computerName = "Local PC";
                                        }
                                    }
                                    catch
                                    {
                                        computerName = "Local PC";
                                    }
                                    _computerNameCache[ipAddress] = computerName;
                                }
                            }
                            else if (ipAddress == "127.0.0.1")
                            {
                                computerName = "Localhost Server";
                            }

                            using var scope = _scopeFactory.CreateScope();
                            var dbContext = scope.ServiceProvider.GetRequiredService<HRContext>();

                            dbContext.UserSessionLogs.Add(new UserSessionLog
                            {
                                Email = email,
                                IpAddress = ipAddress,
                                ComputerName = computerName,
                                DeviceDetails = deviceDetails,
                                AccessTime = DateTime.Now,
                                ActionAccessed = actionAccessed
                            });

                            await dbContext.SaveChangesAsync();
                        }
                        catch
                        {
                            // Catch all to make sure logging never disrupts the main web application workflow
                        }
                    });
                }
            }
        }

        private string ParseUserAgent(string userAgent)
        {
            if (string.IsNullOrEmpty(userAgent)) return "Unknown Device";

            string os = "Unknown OS";
            string browser = "Unknown Browser";

            // OS Detection
            if (userAgent.Contains("Windows")) os = "Windows PC";
            else if (userAgent.Contains("Android")) os = "Android Device";
            else if (userAgent.Contains("iPhone")) os = "iPhone Mobile";
            else if (userAgent.Contains("iPad")) os = "iPad Tablet";
            else if (userAgent.Contains("Macintosh")) os = "Apple Mac";
            else if (userAgent.Contains("Linux")) os = "Linux PC";

            // Browser Detection
            if (userAgent.Contains("Edg/")) browser = "Microsoft Edge";
            else if (userAgent.Contains("Chrome") && !userAgent.Contains("Chromium")) browser = "Google Chrome";
            else if (userAgent.Contains("Safari") && !userAgent.Contains("Chrome")) browser = "Apple Safari";
            else if (userAgent.Contains("Firefox")) browser = "Mozilla Firefox";

            return $"{os} ({browser})";
        }
    }
}
