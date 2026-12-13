#!/usr/bin/env bash
# Starts the dev stack (or the named services) outside VS Code. See scripts/dev_stack.py.
#
# --instances starts the integration instances placed on this machine instead, through
# scripts/dev-instances.py: the adapters of administrator-defined instances and their sidecars.
instances=0
args=()
for arg in "$@"; do
  if [[ $arg == --instances ]]; then
    instances=1
  else
    args+=("$arg")
  fi
done
if [[ $instances == 1 ]]; then
  exec python3 "$(dirname "$0")/dev-instances.py" up "${args[@]}"
fi
exec python3 "$(dirname "$0")/dev_stack.py" up "$@"
