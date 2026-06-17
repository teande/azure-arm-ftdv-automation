# Azure ARM FTDv Lab Automation

This repository contains a lab automation path for deploying a Cisco Secure Firewall Threat Defense Virtual (FTDv) environment in Azure and then registering/configuring that firewall through SCC/CDO and cdFMC.

The repository is split into two main parts:

- `azure-arm/`: ARM templates and deployment parameters for Azure infrastructure.
- `azure-function/FtdConfigurator/`: a .NET isolated Azure Function that finishes FTD onboarding and cdFMC configuration after Azure creates the VM.

## What Gets Deployed

The main ARM template, `azure-arm/ftdv.json`, builds a small routed lab in Azure:

- A resource group, when using `azure-arm/create-rg.json`.
- A VNet with management, diagnostic, inside, outside, inside-transit, and outside-transit subnets.
- An FTDv VM using the Cisco Marketplace image. The default template value is `FTDv-10.0.0`.
- Three Ubuntu test VMs:
  - two inside hosts
  - one outside host with a public IP
- Static private IPs for the FTDv interfaces and Ubuntu hosts.
- Route tables associated with the inside and outside host subnets so traffic crosses the FTDv transit interfaces.
- NSGs for management and data-plane access.
- A deployment script named `triggerFtdConfiguration` that calls the Azure Function after the FTDv and hosts are provisioned.

The template outputs the FTDv management public IP and the outside Ubuntu host public IP.

## Post-Deployment Automation

The Azure Function is exposed through `ConfigureFtd`. The ARM deployment script posts the following values to it:

- SCC/CDO API token and base URL
- cdFMC hostname
- FTD device name
- access policy name
- FTDv management public IP
- FTDv/admin password

`ConfigureFunction.cs` then performs the higher-level firewall workflow:

1. Creates or finds the cdFMC access policy.
2. Creates the FTD device record in SCC/CDO.
3. Polls SCC/CDO for the generated manager registration command.
4. SSHes to the FTDv and runs that generated manager command.
5. Triggers SCC/CDO onboarding.
6. Creates cdFMC security zones, network/host objects, interface configuration, static routes, and access rules.
7. Deploys the configuration to the FTDv.

`SccClient.cs` owns the SCC/CDO registration and SSH onboarding flow. `FmcClient.cs` owns the cdFMC REST API work.

## How To Use

Create the resource group:

```bash
cd azure-arm
az deployment sub create \
  --location EastUS \
  --template-file create-rg.json \
  --parameters virtualNetworkResourceGroup='arm-ftdv-rg'
```

Create a local parameter file from the example:

```bash
cp ftdv-parameter.example.json ftdv-parameter.json
```

The example includes the lab defaults required for the end-to-end deployment path, including the Function App URL. Edit `ftdv-parameter.json` and fill in the Function App key, SCC token, and cdFMC host values. The local `ftdv-parameter.json` file is intentionally ignored by git.

Deploy the lab:

```bash
az deployment group create \
  --name acme-deployment \
  --resource-group arm-ftdv-rg \
  --template-file ftdv.json \
  --parameters @ftdv-parameter.json
```

Get the FTDv management public IP:

```bash
az deployment group show \
  --resource-group arm-ftdv-rg \
  --name acme-deployment \
  --query "properties.outputs.vmMgmtPublicIP.value" \
  -o tsv
```

Get the outside Ubuntu host public IP:

```bash
az deployment group show \
  --resource-group arm-ftdv-rg \
  --name acme-deployment \
  --query "properties.outputs.outsideMachinePublicIP.value" \
  -o tsv
```

## Azure Function Notes

The Function project targets .NET 8 and Azure Functions v4.

For local development:

```bash
cd azure-function/FtdConfigurator
cp local.settings.example.json local.settings.json
```

Fill in local-only values, especially `SCC_TOKEN` and `CDFMC_HOST`, in `local.settings.json`. That file is ignored by git.

Build locally with:

```bash
dotnet build
```

Publish output under `bin/`, `obj/`, or `publish/` should not be committed.

## Sensitive Files

Do not commit live deployment parameter files or local Function settings. They can contain:

- SCC/CDO API tokens
- Azure Function host keys
- cdFMC tenant hostnames
- private keys or certificates

The example files intentionally keep the lab Function URL and FTDv password defaults for repeatable demo deployment. Azure Function keys, SCC/CDO tokens, and cdFMC tenant hostnames should stay local only.

The `.gitignore` is set up to keep local-only files out of normal commits:

- `azure-arm/ftdv-parameter.json`
- `azure-function/FtdConfigurator/local.settings.json`
- Function build output under `bin/`, `obj/`, and `publish/`
- common private key and certificate bundle formats such as `*.pem`, `*.key`, `*.pfx`, and `*.p12`

Before committing, run:

```bash
git status --short --ignored
git add --dry-run .
```

Confirm that only source files, templates, README content, and sanitized examples are listed for commit.
