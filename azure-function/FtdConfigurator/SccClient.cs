using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace FtdConfigurator;

public class SccClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly ILogger _log;

    public SccClient(HttpClient http, string sccBaseUrl, string sccToken, ILogger log)
    {
        _http = http;
        _baseUrl = sccBaseUrl.TrimEnd('/');
        _log = log;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sccToken);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Step 1: Provision FTD device in CDO. Returns the device UID.
    /// </summary>
    public async Task<string> CreateFtdDeviceAsync(string name, string accessPolicyUid,
        string performanceTier = "FTDv50")
    {
        var url = $"{_baseUrl}/api/rest/v1/inventory/devices/ftds";
        var body = new
        {
            name,
            deviceType = "CDFMC_MANAGED_FTD",
            fmcAccessPolicyUid = accessPolicyUid,
            performanceTier,
            @virtual = true,
            licenses = new[] { "BASE" }
        };

        var doc = await PostJsonAsync(url, body);
        var raw = doc.RootElement.ToString();
        _log.LogInformation("SCC CreateFtdDevice response: {Response}", raw);

        var entityUid = doc.RootElement.GetProperty("entityUid").GetString()!;

        if (doc.RootElement.TryGetProperty("transactionPollingUrl", out var pollUrl))
        {
            _log.LogInformation("Polling transaction: {Url}", pollUrl.GetString());
            await PollTransactionAsync(pollUrl.GetString()!);
        }

        _log.LogInformation("FTD device created with UID: {Uid}", entityUid);
        return entityUid;
    }

    /// <summary>
    /// Step 1b: Get the generated CLI command from the device record.
    /// </summary>
    public async Task<string> GetGeneratedCommandAsync(string deviceUid, int maxRetries = 20)
    {
        var url = $"{_baseUrl}/aegis/rest/v1/services/targets/devices/{deviceUid}";

        for (int i = 1; i <= maxRetries; i++)
        {
            var doc = await GetJsonAsync(url);

            if (doc.RootElement.TryGetProperty("metadata", out var metadata) &&
                metadata.TryGetProperty("generatedCommand", out var cmd) &&
                !string.IsNullOrEmpty(cmd.GetString()))
            {
                _log.LogInformation("Generated onboarding command retrieved");
                return cmd.GetString()!;
            }

            _log.LogInformation("Waiting for generated command... attempt {Attempt}/{Max}", i, maxRetries);
            await Task.Delay(TimeSpan.FromSeconds(15));
        }

        throw new TimeoutException("Generated command not available after polling");
    }

    /// <summary>
    /// Step 3: Trigger onboarding after SSH command has been sent to FTDv.
    /// </summary>
    public async Task OnboardDeviceAsync(string deviceUid)
    {
        var url = $"{_baseUrl}/api/rest/v1/inventory/devices/ftds/register";
        var body = new { ftdUid = deviceUid };

        var doc = await PostJsonAsync(url, body);
        var raw = doc.RootElement.ToString();
        _log.LogInformation("SCC OnboardDevice response: {Response}", raw);

        if (doc.RootElement.TryGetProperty("transactionPollingUrl", out var pollUrl))
        {
            _log.LogInformation("Polling onboarding transaction: {Url}", pollUrl.GetString());
            await PollTransactionAsync(pollUrl.GetString()!);
        }

        _log.LogInformation("FTD device onboarding complete");
    }

    /// <summary>
    /// Delete/deregister FTD device from CDO.
    /// </summary>
    public async Task DeleteDeviceAsync(string deviceUid)
    {
        var url = $"{_baseUrl}/aegis/rest/v1/services/targets/devices/{deviceUid}";
        var resp = await _http.DeleteAsync(url);
        resp.EnsureSuccessStatusCode();
        _log.LogInformation("FTD device {Uid} deleted from CDO", deviceUid);
    }

    // ── SSH onboarding command to FTDv (Step 2) ──

    public static async Task SshOnboardCommandAsync(string ftdvIp, string username, string password,
        string generatedCommand, ILogger log, int bootTimeoutMinutes = 15, int verifyTimeoutMinutes = 5)
    {
        // Phase A: Poll SSH until FTDv is booted and ready (look for ">" prompt)
        log.LogInformation("Polling SSH on {Ip} — waiting for FTDv to boot...", ftdvIp);
        var bootDeadline = DateTime.UtcNow.AddMinutes(bootTimeoutMinutes);
        int bootAttempt = 0;

        while (DateTime.UtcNow < bootDeadline)
        {
            bootAttempt++;
            try
            {
                using var client = new Renci.SshNet.SshClient(ftdvIp, 22, username, password);
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(30);
                client.Connect();

                using var shell = client.CreateShellStream("terminal", 80, 24, 800, 600, 1024);
                await Task.Delay(5000);

                var prompt = shell.Read();
                log.LogInformation("SSH boot poll attempt {Attempt} — prompt: {Prompt}", bootAttempt, prompt);

                if (prompt.Contains(">", StringComparison.OrdinalIgnoreCase))
                {
                    log.LogInformation("FTDv is booted and CLI-ready after {Attempt} attempts", bootAttempt);
                    client.Disconnect();
                    break;
                }

                client.Disconnect();
            }
            catch (Exception ex)
            {
                log.LogInformation("SSH boot poll attempt {Attempt} — not ready: {Error}", bootAttempt, ex.Message);
            }

            if (DateTime.UtcNow.AddSeconds(30) > bootDeadline)
                throw new TimeoutException($"FTDv SSH not ready after {bootTimeoutMinutes} minutes");

            await Task.Delay(TimeSpan.FromSeconds(30));
        }

        // Phase B: Send the configure manager command and verify it took
        log.LogInformation("Sending configure manager command...");
        for (int attempt = 1; attempt <= 6; attempt++)
        {
            try
            {
                using var client = new Renci.SshNet.SshClient(ftdvIp, 22, username, password);
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(30);
                client.Connect();

                using var shell = client.CreateShellStream("terminal", 80, 24, 800, 600, 1024);
                await Task.Delay(5000);
                shell.Read();

                shell.WriteLine(generatedCommand);

                var deadline = DateTime.UtcNow.AddSeconds(60);
                var output = "";
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(3000);
                    output += shell.Read();
                    if (output.Contains("manager successfully configured", StringComparison.OrdinalIgnoreCase) ||
                        output.Contains("already been configured", StringComparison.OrdinalIgnoreCase))
                    {
                        log.LogInformation("Configure manager confirmed: {Output}", output);
                        client.Disconnect();
                        goto verify;
                    }
                }

                log.LogInformation("Configure manager output (attempt {Attempt}): {Output}", attempt, output);
                client.Disconnect();

                if (output.Contains("transition in progress", StringComparison.OrdinalIgnoreCase) ||
                    output.Contains("try again later", StringComparison.OrdinalIgnoreCase))
                {
                    log.LogInformation("Manager transition in progress — waiting 30s before retry...");
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    continue;
                }

                if (output.Contains(">", StringComparison.OrdinalIgnoreCase))
                    goto verify;
            }
            catch (Exception ex)
            {
                log.LogWarning("Configure manager attempt {Attempt} failed: {Error}", attempt, ex.Message);
                if (attempt == 6) throw;
                await Task.Delay(TimeSpan.FromSeconds(15));
            }
        }

        verify:
        // Phase C: Poll "show managers" until a manager is configured
        log.LogInformation("Verifying manager registration with 'show managers'...");
        var verifyDeadline = DateTime.UtcNow.AddMinutes(verifyTimeoutMinutes);
        int verifyAttempt = 0;

        while (DateTime.UtcNow < verifyDeadline)
        {
            verifyAttempt++;
            try
            {
                using var client = new Renci.SshNet.SshClient(ftdvIp, 22, username, password);
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(30);
                client.Connect();

                using var shell = client.CreateShellStream("terminal", 80, 24, 800, 600, 1024);
                await Task.Delay(5000);
                shell.Read();

                shell.WriteLine("show managers");
                await Task.Delay(5000);
                var output = shell.Read();
                log.LogInformation("show managers attempt {Attempt}: {Output}", verifyAttempt, output);

                client.Disconnect();

                if (!output.Contains("no managers configured", StringComparison.OrdinalIgnoreCase))
                {
                    log.LogInformation("Manager registration verified after {Attempt} checks", verifyAttempt);
                    return;
                }
            }
            catch (Exception ex)
            {
                log.LogWarning("show managers check {Attempt} failed: {Error}", verifyAttempt, ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(20));
        }

        throw new TimeoutException($"'show managers' still shows no manager after {verifyTimeoutMinutes} minutes");
    }

    // ── Internal helpers ──

    private async Task<string> PollTransactionAsync(string transactionUrl, int maxWaitMinutes = 15)
    {
        var deadline = DateTime.UtcNow.AddMinutes(maxWaitMinutes);

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            var doc = await GetJsonAsync(transactionUrl);
            var raw = doc.RootElement.ToString();
            _log.LogInformation("Transaction poll response: {Response}", raw);

            string? status = null;
            if (doc.RootElement.TryGetProperty("cdoTransactionStatus", out var cdoStatus))
                status = cdoStatus.GetString();
            else if (doc.RootElement.TryGetProperty("transactionStatusMessage", out var tsm))
                status = tsm.GetString();

            _log.LogInformation("Transaction status: {Status}", status);

            if (status == "DONE" || status == "COMPLETED")
            {
                if (doc.RootElement.TryGetProperty("entityUid", out var uid))
                    return uid.GetString()!;
                return "OK";
            }
            if (status == "ERROR" || status == "FAILED")
            {
                var detail = doc.RootElement.TryGetProperty("transactionDetails", out var d)
                    ? d.GetString() : "No details";
                throw new Exception($"Transaction failed: {detail}");
            }
        }

        throw new TimeoutException($"Transaction timed out after {maxWaitMinutes} minutes");
    }

    private async Task<JsonDocument> GetJsonAsync(string url)
    {
        var resp = await _http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }

    private async Task<JsonDocument> PostJsonAsync(string url, object body)
    {
        var json = JsonSerializer.Serialize(body);
        _log.LogInformation("SCC POST {Url} body: {Body}", url, json);
        var resp = await _http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
        if (!resp.IsSuccessStatusCode)
        {
            var errorBody = await resp.Content.ReadAsStringAsync();
            _log.LogError("SCC POST failed {StatusCode}: {Error}", resp.StatusCode, errorBody);
            throw new HttpRequestException($"SCC POST {resp.StatusCode}: {errorBody}");
        }
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }
}
