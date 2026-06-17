using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FtdConfigurator;

public class ConfigureFunction
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<ConfigureFunction> _log;

    public ConfigureFunction(IHttpClientFactory httpFactory, ILogger<ConfigureFunction> log)
    {
        _httpFactory = httpFactory;
        _log = log;
    }

    /// <summary>
    /// Full end-to-end: register FTD in CDO, configure via cdFMC, deploy.
    /// Called by ARM deploymentScript after FTDv VM is provisioned.
    /// </summary>
    [Function("ConfigureFtd")]
    public async Task<HttpResponseData> RunAsync(
        [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequestData req)
    {
        var body = await JsonDocument.ParseAsync(req.Body);
        var root = body.RootElement;

        var sccToken = GetRequired(root, "scc_token");
        var sccBaseUrl = GetOptional(root, "scc_base_url", "https://us.manage.security.cisco.com");
        var cdfmcHost = GetRequired(root, "cdfmc_host");
        var ftdName = GetRequired(root, "ftd_name");
        var accessPolicy = GetRequired(root, "access_policy");
        var ftdvMgmtIp = GetRequired(root, "ftdv_mgmt_ip");
        var ftdvPassword = GetOptional(root, "ftdv_password", "Cisco@123");

        var insideZone = GetOptional(root, "inside_zone", "arm_InZone02");
        var outsideZone = GetOptional(root, "outside_zone", "arm_OutZone02");
        var insideNicName = GetOptional(root, "inside_nic_name", "inside");
        var insideNicInterface = GetOptional(root, "inside_nic_interface", "Ethernet0/0");
        var outsideNicName = GetOptional(root, "outside_nic_name", "outside01");
        var outsideNicInterface = GetOptional(root, "outside_nic_interface", "Ethernet0/1");
        var insideTransitGwIp = GetOptional(root, "inside_transit_gw_ip", "10.4.4.1");
        var outsideTransitGwIp = GetOptional(root, "outside_transit_gw_ip", "10.4.5.1");
        var bootTimeoutMin = int.Parse(GetOptional(root, "boot_timeout_minutes", "15"));

        try
        {
            // ── Phase 0: Create access policy on cdFMC (prerequisite for SCC registration) ──
            _log.LogInformation("=== Phase 0: Create Access Policy on cdFMC ===");

            var fmcHttp = _httpFactory.CreateClient("FmcClient");
            var fmc = new FmcClient(fmcHttp, cdfmcHost, sccToken, _log);

            var policyId = await fmc.CreateAccessPolicyAsync(accessPolicy);
            _log.LogInformation("Access policy ID: {PolicyId}", policyId);

            // ── Phase 1: Device Registration via SCC/CDO API ──
            _log.LogInformation("=== Phase 1: Device Registration ===");

            var sccHttp = _httpFactory.CreateClient("SccClient");
            var scc = new SccClient(sccHttp, sccBaseUrl, sccToken, _log);

            var deviceUid = await scc.CreateFtdDeviceAsync(ftdName, policyId);
            var generatedCommand = await scc.GetGeneratedCommandAsync(deviceUid);

            await SccClient.SshOnboardCommandAsync(ftdvMgmtIp, "admin", ftdvPassword, generatedCommand, _log,
                bootTimeoutMinutes: bootTimeoutMin);

            _log.LogInformation("Waiting 120s for SFtunnel to establish before onboarding...");
            await Task.Delay(TimeSpan.FromSeconds(120));

            await scc.OnboardDeviceAsync(deviceUid);

            _log.LogInformation("Waiting 120s for device initial sync with cdFMC...");
            await Task.Delay(TimeSpan.FromSeconds(120));

            // ── Phase 2: FMC Configuration via cdFMC REST API ──
            _log.LogInformation("=== Phase 2: FMC Configuration ===");

            var deviceId = await fmc.GetDeviceIdAsync(ftdName);

            // Security zones
            var inZoneId = await fmc.CreateSecurityZoneAsync(insideZone);
            var outZoneId = await fmc.CreateSecurityZoneAsync(outsideZone);

            // Physical interfaces
            var (outsideIntId, _) = await fmc.GetPhysicalInterfaceAsync(deviceId, outsideNicInterface);
            await fmc.ConfigureInterfaceAsync(deviceId, outsideIntId, outsideNicName, outZoneId, outsideNicInterface);

            var (insideIntId, _) = await fmc.GetPhysicalInterfaceAsync(deviceId, insideNicInterface);
            await fmc.ConfigureInterfaceAsync(deviceId, insideIntId, insideNicName, inZoneId, insideNicInterface);

            // Network objects for subnets
            var insideSubnetId = await fmc.CreateNetworkObjectAsync("arm_Inside-subnet", "10.4.2.0/24");
            var outsideSubnetId = await fmc.CreateNetworkObjectAsync("arm_Outside-subnet", "10.4.3.0/24");

            // Host objects for transit gateways
            var insideTransitGwId = await fmc.CreateHostObjectAsync("arm_Inside-Transit-GW", insideTransitGwIp);
            var outsideTransitGwId = await fmc.CreateHostObjectAsync("arm_Outside-Transit-GW", outsideTransitGwIp);

            // Static routes — subnet-specific via transit gateways
            await fmc.CreateStaticRouteAsync(deviceId, insideNicName, insideSubnetId, "arm_Inside-subnet",
                insideTransitGwId, "arm_Inside-Transit-GW", 25);
            await fmc.CreateStaticRouteAsync(deviceId, outsideNicName, outsideSubnetId, "arm_Outside-subnet",
                outsideTransitGwId, "arm_Outside-Transit-GW", 25);

            // Access rules — block-out-to-in + inspect-all (baseline ARM demo state)
            await fmc.CreateAccessRuleAsync(policyId, "block-out-to-in", "BLOCK", outZoneId, inZoneId);
            await fmc.CreateAccessRuleAsync(policyId, "inspect-all", "ALLOW", logEnd: true);

            // Deploy
            await fmc.DeployAsync(deviceId);
            await fmc.WaitForDeploymentAsync(deviceId);

            _log.LogInformation("=== Configuration complete ===");

            var response = req.CreateResponse(HttpStatusCode.OK);
            await response.WriteAsJsonAsync(new
            {
                status = "success",
                device_id = deviceId,
                device_uid = deviceUid,
                policy_id = policyId,
                inside_zone_id = inZoneId,
                outside_zone_id = outZoneId
            });
            return response;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Configuration failed");
            var response = req.CreateResponse(HttpStatusCode.InternalServerError);
            await response.WriteAsJsonAsync(new { status = "error", message = ex.Message });
            return response;
        }
    }

    private static string GetRequired(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var val) ? val.GetString()!
            : throw new ArgumentException($"Missing required parameter: {prop}");

    private static string GetOptional(JsonElement root, string prop, string defaultValue) =>
        root.TryGetProperty(prop, out var val) ? val.GetString() ?? defaultValue : defaultValue;
}
