#!/usr/bin/env bash
# Выкатка API ИИ-гида в контейнер ob-aiguide (Orbit). С ПК, из Git Bash:
#   bash deploy/deploy.sh
# Шаги: тесты (без сети и ключей) → dotnet publish linux-x64 (self-contained) → архив без секретов → ssh ob-aiguide → remote.sh
# (blue/green без простоя, откат при провале /health). Ключи сюда не попадают: они лежат на сервере в /etc/orbit/aiguide.env.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
host=${DEPLOY_HOST:-ob-aiguide}
release=$(date +%Y%m%d-%H%M%S)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

echo "[deploy] тесты"
dotnet test "$root/tests/NovguGuide.Guide.Tests" -c Release --nologo -v q >"$work/test.log" 2>&1 || { tail -30 "$work/test.log"; echo "[deploy] тесты красные — стоп" >&2; exit 1; }
grep -E "Пройден|Passed" "$work/test.log" | tail -1

echo "[deploy] publish"
dotnet publish "$root/src/NovguGuide.Server" -c Release -r linux-x64 --self-contained true --nologo -v q -o "$work/app" >"$work/publish.log" 2>&1 || { tail -30 "$work/publish.log"; exit 1; }
mkdir -p "$work/app/deploy"
# переводы строк — только LF (скрипт и unit выполняются на Linux)
for f in aiguide@.service remote.sh; do tr -d '\r' < "$root/deploy/$f" > "$work/app/deploy/$f"; done
# веб-приложение (собирает UI: web/dist) — только по DEPLOY_WEB=1: едет тем же архивом и выкладывается в /opt/aiguide/web
if [[ ${DEPLOY_WEB:-0} == 1 && -f "$root/web/dist/index.html" ]]; then
    cp -r "$root/web/dist" "$work/app/web"
    echo "[deploy] веб-приложение: $(find "$work/app/web" -type f | wc -l) файлов"
else
    echo "[deploy] статика на сервере не меняется (выложить web/dist: DEPLOY_WEB=1)"
fi
# в архив не должен попасть ни один файл с ключами и ни один кэш
if find "$work/app" \( -iname 'secrets*.json' -o -iname '*.env' -o -path '*/cache/*' -o -iname 'appsettings.Development*.json' \) | grep -q .; then
    find "$work/app" \( -iname 'secrets*.json' -o -iname '*.env' -o -path '*/cache/*' -o -iname 'appsettings.Development*.json' \)
    echo "[deploy] в публикации лишние файлы — стоп" >&2; exit 1
fi
tar -C "$work/app" -czf "$work/release.tgz" .
echo "[deploy] архив $(du -h "$work/release.tgz" | cut -f1), релиз $release"

ssh "$host" "df -h / | tail -1"
scp -q "$work/release.tgz" "$host:/tmp/aiguide-$release.tgz"
ssh "$host" "set -e; sudo install -d /opt/aiguide/releases/$release; sudo tar -C /opt/aiguide/releases/$release --no-same-owner -xzf /tmp/aiguide-$release.tgz; rm -f /tmp/aiguide-$release.tgz; sudo bash /opt/aiguide/releases/$release/deploy/remote.sh $release"
echo "[deploy] готово: $release"
