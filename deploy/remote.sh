#!/usr/bin/env bash
# Серверная часть выкатки (под sudo на ob-aiguide). Запускает deploy/deploy.sh с ПК:
#   remote.sh <имя релиза в /opt/aiguide/releases>
# Новый цвет запускается рядом со старым на том же :8000, ждёт /health; только потом старый получает SIGTERM и доливает
# открытые запросы. Новый не поднялся — он останавливается, старый продолжает работать (откат без простоя).
set -euo pipefail

SVC=aiguide
SVC_USER=orbit-aiguide
BASE=/opt/aiguide
STATE=/var/lib/aiguide
release=${1:?укажите релиз}
dir=$BASE/releases/$release
[[ -f $dir/NovguGuide.Server ]] || { echo "нет $dir/NovguGuide.Server" >&2; exit 1; }
# архив собран на Windows: флаги исполняемых файлов ставим здесь
chmod 755 "$dir/NovguGuide.Server" "$dir/createdump" 2>/dev/null || true
chmod -R go-w "$dir"

log() { echo "[remote] $*"; echo "$(date -Is) $release $*" >> "$STATE/deploy.log"; }

id "$SVC_USER" >/dev/null 2>&1 || useradd --system --home-dir "$STATE" --shell /usr/sbin/nologin "$SVC_USER"
install -d -o "$SVC_USER" -g "$SVC_USER" -m 750 "$STATE" "$STATE/cache"
install -d -m 755 /etc/aiguide
[[ -f /etc/orbit/$SVC.env ]] && { chown "root:$SVC_USER" "/etc/orbit/$SVC.env"; chmod 640 "/etc/orbit/$SVC.env"; }
printf 'ASPNETCORE_URLS=http://0.0.0.0:8000;http://127.0.0.1:8101\n' > /etc/aiguide/blue.env
printf 'ASPNETCORE_URLS=http://0.0.0.0:8000;http://127.0.0.1:8102\n' > /etc/aiguide/green.env
# статика веб-приложения: /opt/aiguide/web — ссылка на последнюю выложенную сборку (каталог должен существовать до старта)
install -d -m 755 "$BASE/web-releases" "$BASE/web-releases/empty"
if [[ -d $dir/web ]]; then
    rm -rf "$BASE/web-releases/$release"
    cp -a "$dir/web" "$BASE/web-releases/$release"
    chmod -R go-w,a+rX "$BASE/web-releases/$release"
    ln -sfn "$BASE/web-releases/$release" "$BASE/web"
    log "веб-приложение: $release"
elif [[ ! -e $BASE/web ]]; then
    ln -sfn "$BASE/web-releases/empty" "$BASE/web"
fi
install -m 644 "$dir/deploy/aiguide@.service" /etc/systemd/system/aiguide@.service
systemctl daemon-reload

active=$(cat "$STATE/active_color" 2>/dev/null || echo none)
new=blue; [[ $active == blue ]] && new=green
port=8101; [[ $new == green ]] && port=8102
prev_link=$(readlink "$BASE/$new" 2>/dev/null || true)
ln -sfn "$dir" "$BASE/$new"
log "старт $new (активный: $active)"
systemctl restart "$SVC@$new"

ok=0
for _ in $(seq 60); do
    if curl -fsS -m 3 "http://127.0.0.1:$port/health" >/dev/null 2>&1; then ok=1; break; fi
    systemctl is-failed --quiet "$SVC@$new" && break
    sleep 2
done
if [[ $ok != 1 ]]; then
    log "ОТКАТ: $new не ответил на /health"
    journalctl -u "$SVC@$new" -n 30 --no-pager | sed 's/^/  /' || true
    systemctl stop "$SVC@$new" || true
    if [[ -n $prev_link ]]; then ln -sfn "$prev_link" "$BASE/$new"; else rm -f "$BASE/$new"; fi
    exit 1
fi

echo "$new" > "$STATE/active_color"
rm -f "$STATE"/ready-*
touch "$STATE/ready-$new"
systemctl enable "$SVC@$new" >/dev/null 2>&1
if [[ $active != none ]]; then
    systemctl disable "$SVC@$active" >/dev/null 2>&1 || true
    # старый доливает открытые запросы (TimeoutStopSec) — не ждём его здесь
    systemctl stop --no-block "$SVC@$active"
fi
log "готово: активный $new"

# релизы: три последних и те, на которые смотрят цвета
keep=$( { ls -1t "$BASE/releases" | head -3; basename "$(readlink "$BASE/blue" 2>/dev/null || echo x)"; basename "$(readlink "$BASE/green" 2>/dev/null || echo x)"; } | sort -u)
for r in $(ls -1 "$BASE/releases"); do grep -qx "$r" <<<"$keep" || rm -rf "${BASE:?}/releases/$r"; done
# сборки веба: три последних и текущая
wkeep=$( { ls -1t "$BASE/web-releases" | grep -vx empty | head -3; basename "$(readlink "$BASE/web" 2>/dev/null || echo x)"; echo empty; } | sort -u)
for r in $(ls -1 "$BASE/web-releases"); do grep -qx "$r" <<<"$wkeep" || rm -rf "${BASE:?}/web-releases/$r"; done
