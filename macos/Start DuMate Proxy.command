#!/bin/zsh -f
set -eu

export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
unset NODE_OPTIONS NODE_USE_ENV_PROXY DUMATE_USER_DATA_DIR
repo_root="$(cd "$(dirname "$0")/.." && pwd)"
if ! command -v node >/dev/null || ! node -e 'process.exit(Number(process.versions.node.split(".")[0]) >= 22 ? 0 : 1)'; then
  print -u2 '請先安裝 Node.js 22 或以上版本，然後重新開啟此捷徑。'
  exit 1
fi
exec node "$repo_root/start-proxy.mjs" --console
