#!/usr/bin/env bash
set -euo pipefail

# Called from the Terraform root. Values are environment variables, never shell expressions.
for name in ARM_CLIENT_ID ARM_TENANT_ID ARM_SUBSCRIPTION_ID TERRAFORM_STATE_RESOURCE_GROUP_NAME TERRAFORM_STATE_STORAGE_ACCOUNT_NAME TERRAFORM_STATE_CONTAINER_NAME DEPLOYMENT_ID; do
  if [[ -z "${!name:-}" ]]; then
    echo "::error::Missing required setting: $name"
    exit 1
  fi
done
if [[ ! "$DEPLOYMENT_ID" =~ ^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$ ]]; then
  echo '::error::Deployment ID must contain 1-63 lowercase letters, digits, or interior hyphens.'
  exit 1
fi
if [[ ! "$ARM_SUBSCRIPTION_ID" =~ ^[0-9a-fA-F-]{36}$ ]]; then
  echo '::error::Invalid subscription ID.'
  exit 1
fi
key="route66/${ARM_SUBSCRIPTION_ID,,}/${DEPLOYMENT_ID}.tfstate"
# Only the deployment ID is needed to identify this run during recovery.
if [[ "${GITHUB_ACTIONS:-}" == true ]]; then
  echo "::add-mask::${ARM_SUBSCRIPTION_ID,,}"
fi
echo "Terraform target: $DEPLOYMENT_ID"
if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
  printf 'Terraform target: `%s`\n' "$DEPLOYMENT_ID" >> "$GITHUB_STEP_SUMMARY"
fi
exec terraform init -input=false -lockfile=readonly -lock-timeout=90s \
  -backend-config="resource_group_name=$TERRAFORM_STATE_RESOURCE_GROUP_NAME" \
  -backend-config="storage_account_name=$TERRAFORM_STATE_STORAGE_ACCOUNT_NAME" \
  -backend-config="container_name=$TERRAFORM_STATE_CONTAINER_NAME" \
  -backend-config="key=$key"
