# macOS Keychain login helper for Azure DevOps CLI
#
# One-time setup:
#   security add-generic-password -a "$USER" -s AZDO_PAT -w "YOUR_PAT" -U
#
# Add to ~/.zshrc (AZDO_ORG is required; there is no default org):
#   export AZDO_ORG=<your-org>
#   source <skill folder>/templates/azdo-login-macos.zsh
#
# Usage:
#   azdo-login
#   pwsh .agents/scripts/azure-devops-cli/ensure-azure-devops.ps1

azdo-login() {
  if [[ -z "${AZDO_ORG:-}" ]]; then
    print -u2 "azdo-login: set AZDO_ORG to your Azure DevOps organization slug first (export AZDO_ORG=<your-org>)"
    return 1
  fi
  local org="${AZDO_ORG}"
  export AZURE_DEVOPS_EXT_PAT="$(security find-generic-password -s AZDO_PAT -w)"
  az devops login --organization "https://dev.azure.com/${org}"
}
