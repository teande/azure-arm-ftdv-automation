using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace FtdConfigurator;

public class FmcClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly ILogger _log;
    private string? _domainUuid;

    public FmcClient(HttpClient http, string cdfmcHost, string sccToken, ILogger log)
    {
        _http = http;
        _baseUrl = $"https://{cdfmcHost}";
        _token = sccToken;
        _log = log;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sccToken);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<string> GetDomainUuidAsync()
    {
        if (_domainUuid != null) return _domainUuid;

        var resp = await _http.GetAsync($"{_baseUrl}/api/fmc_platform/v1/info/domain");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        _domainUuid = doc.RootElement.GetProperty("items")[0].GetProperty("uuid").GetString()!;
        _log.LogInformation("FMC domain UUID: {Uuid}", _domainUuid);
        return _domainUuid;
    }

    private async Task<string> ConfigUrl(string path)
    {
        var domain = await GetDomainUuidAsync();
        return $"{_baseUrl}/api/fmc_config/v1/domain/{domain}/{path}";
    }

    // ── GET helpers ──

    public async Task<string> GetAccessPolicyIdAsync(string policyName)
    {
        var url = await ConfigUrl("policy/accesspolicies?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == policyName)
                return item.GetProperty("id").GetString()!;
        }
        throw new Exception($"Access policy '{policyName}' not found");
    }

    public async Task<string> GetDeviceIdAsync(string deviceName)
    {
        var url = await ConfigUrl("devices/devicerecords?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == deviceName)
                return item.GetProperty("id").GetString()!;
        }
        throw new Exception($"Device '{deviceName}' not found");
    }

    public async Task<(string id, string name)> GetPhysicalInterfaceAsync(string deviceId, string interfaceName)
    {
        var url = await ConfigUrl($"devices/devicerecords/{deviceId}/physicalinterfaces?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == interfaceName)
                return (item.GetProperty("id").GetString()!, item.GetProperty("name").GetString()!);
        }
        throw new Exception($"Interface '{interfaceName}' not found on device {deviceId}");
    }

    public async Task<string> GetSecurityZoneIdAsync(string zoneName)
    {
        var url = await ConfigUrl("object/securityzones?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == zoneName)
                return item.GetProperty("id").GetString()!;
        }
        throw new Exception($"Security zone '{zoneName}' not found");
    }

    public async Task<string?> FindObjectIdAsync(string objectType, string name)
    {
        var url = await ConfigUrl($"object/{objectType}?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == name)
                return item.GetProperty("id").GetString()!;
        }
        return null;
    }

    // ── CREATE helpers ──

    public async Task<string> CreateAccessPolicyAsync(string name)
    {
        var existing = await FindAccessPolicyIdAsync(name);
        if (existing != null) return existing;

        var url = await ConfigUrl("policy/accesspolicies");
        var body = new
        {
            name,
            type = "AccessPolicy",
            defaultAction = new
            {
                action = "BLOCK",
                logBegin = true,
                sendEventsToFMC = true,
                type = "AccessPolicyDefaultAction"
            }
        };
        var doc = await PostJsonAsync(url, body);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<string?> FindAccessPolicyIdAsync(string name)
    {
        var url = await ConfigUrl("policy/accesspolicies?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == name)
                return item.GetProperty("id").GetString()!;
        }
        return null;
    }

    public async Task<string> CreateSecurityZoneAsync(string name)
    {
        var existing = await FindSecurityZoneAsync(name);
        if (existing != null) return existing;

        var url = await ConfigUrl("object/securityzones");
        var body = new { name, interfaceMode = "ROUTED", type = "SecurityZone" };
        var doc = await PostJsonAsync(url, body);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task<string> CreateHostObjectAsync(string name, string ip)
    {
        var existing = await FindObjectIdAsync("hosts", name);
        if (existing != null) return existing;

        var url = await ConfigUrl("object/hosts");
        var body = new { name, value = ip, type = "Host" };
        var doc = await PostJsonAsync(url, body);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task<string> CreateNetworkObjectAsync(string name, string prefix)
    {
        var existing = await FindObjectIdAsync("networks", name);
        if (existing != null) return existing;

        var url = await ConfigUrl("object/networks");
        var body = new { name, value = prefix, type = "Network" };
        var doc = await PostJsonAsync(url, body);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task ConfigureInterfaceAsync(string deviceId, string interfaceId, string logicalName,
        string securityZoneId, string interfaceName)
    {
        var url = await ConfigUrl($"devices/devicerecords/{deviceId}/physicalinterfaces/{interfaceId}");
        var body = JsonSerializer.Serialize(new
        {
            type = "PhysicalInterface",
            managementOnly = false,
            MTU = 1500,
            ipv4 = new
            {
                dhcp = new
                {
                    enableDefaultRouteDHCP = false,
                    dhcpRouteMetric = 1
                }
            },
            securityZone = new { id = securityZoneId, type = "SecurityZone" },
            mode = "NONE",
            ifname = logicalName,
            enabled = true,
            name = interfaceName,
            id = interfaceId
        });

        var resp = await _http.PutAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        _log.LogInformation("Configured interface {Name} ({LogicalName})", interfaceName, logicalName);
    }

    public async Task CreateStaticRouteAsync(string deviceId, string interfaceLogicalName,
        string destNetworkId, string destNetworkName, string gwHostId, string gwHostName, int metric)
    {
        var url = await ConfigUrl($"devices/devicerecords/{deviceId}/routing/ipv4staticroutes");
        var body = new
        {
            interfaceName = interfaceLogicalName,
            selectedNetworks = new[] { new { type = "Network", id = destNetworkId, name = destNetworkName } },
            gateway = new { @object = new { type = "Host", id = gwHostId, name = gwHostName } },
            metricValue = metric,
            type = "IPv4StaticRoute",
            isTunneled = false
        };
        await PostJsonAsync(url, body);
        _log.LogInformation("Created static route via {Interface}, metric {Metric}", interfaceLogicalName, metric);
    }

    public async Task<string> CreateAccessRuleAsync(string policyId, string name, string action,
        string? sourceZoneId = null, string? destZoneId = null, int? insertBefore = null, bool logEnd = false)
    {
        var url = await ConfigUrl($"policy/accesspolicies/{policyId}/accessrules");
        var body = new Dictionary<string, object>
        {
            ["name"] = name,
            ["action"] = action,
            ["enabled"] = true,
            ["sendEventsToFMC"] = true,
            ["logBegin"] = true,
            ["logEnd"] = logEnd,
            ["type"] = "AccessRule"
        };
        if (sourceZoneId != null)
            body["sourceZones"] = new { objects = new[] { new { id = sourceZoneId, type = "SecurityZone" } } };
        if (destZoneId != null)
            body["destinationZones"] = new { objects = new[] { new { id = destZoneId, type = "SecurityZone" } } };
        if (insertBefore.HasValue)
            body["insertBefore"] = insertBefore.Value;

        var doc = await PostJsonAsync(url, body);
        _log.LogInformation("Created access rule '{Name}' ({Action})", name, action);
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    public async Task DeployAsync(string deviceId)
    {
        var domain = await GetDomainUuidAsync();
        var url = $"{_baseUrl}/api/fmc_config/v1/domain/{domain}/deployment/deploymentrequests";
        var body = JsonSerializer.Serialize(new
        {
            type = "DeploymentRequest",
            version = "0000000000",
            forceDeploy = true,
            ignoreWarning = true,
            deviceList = new[] { deviceId }
        });

        var resp = await _http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
        _log.LogInformation("Deployment triggered for device {DeviceId}, status: {Status}", deviceId, resp.StatusCode);
    }

    public async Task<bool> WaitForDeploymentAsync(string deviceId, int maxWaitMinutes = 10)
    {
        var url = await ConfigUrl("deployment/deployabledevices");
        var deadline = DateTime.UtcNow.AddMinutes(maxWaitMinutes);

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            var doc = await GetJsonAsync(url);
            bool stillDeployable = false;
            if (doc.RootElement.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.TryGetProperty("device", out var dev) &&
                        dev.TryGetProperty("id", out var id) &&
                        id.GetString() == deviceId)
                    {
                        stillDeployable = true;
                        break;
                    }
                }
            }
            if (!stillDeployable)
            {
                _log.LogInformation("Deployment completed for device {DeviceId}", deviceId);
                return true;
            }
            _log.LogInformation("Deployment in progress...");
        }

        _log.LogWarning("Deployment timed out after {Minutes} minutes", maxWaitMinutes);
        return false;
    }

    // ── HTTP primitives ──

    private async Task<JsonDocument> GetJsonAsync(string url)
    {
        var resp = await _http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }

    private async Task<JsonDocument> PostJsonAsync(string url, object body)
    {
        var json = JsonSerializer.Serialize(body);
        var resp = await _http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
        if (!resp.IsSuccessStatusCode)
        {
            var errorBody = await resp.Content.ReadAsStringAsync();
            _log.LogError("FMC POST failed {StatusCode}: {Error}", resp.StatusCode, errorBody);
            throw new HttpRequestException($"FMC POST {resp.StatusCode}: {errorBody}");
        }
        return await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
    }

    private async Task<string?> FindSecurityZoneAsync(string name)
    {
        var url = await ConfigUrl("object/securityzones?offset=0&limit=1000");
        var doc = await GetJsonAsync(url);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == name)
                return item.GetProperty("id").GetString()!;
        }
        return null;
    }
}
