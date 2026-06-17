```bash
# To create the resource group where the VMs will be deployed
az deployment sub create --location EastUS --template-file create-rg.json --parameters virtualNetworkResourceGroup='arm-ftdv-rg'

# To deploy the FTDv and the Ubuntu machine using the ARM template
az deployment group create --name acme-deployment --resource-group arm-ftdv-rg --template-file ftdv.json --parameters @ftdv-parameter.json

# For getting the public IP address of the management interface of FTDv
az deployment group show \
  --resource-group arm-ftdv-rg \
  --name acme-deployment \
  --query "properties.outputs.vmMgmtPublicIP.value" -o tsv

# For getting the public IP address of the outside Ubuntu Machine
az deployment group show \
  --resource-group arm-ftdv-rg \
  --name acme-deployment \
  --query "properties.outputs.outsideMachinePublicIP.value" -o tsv
```
