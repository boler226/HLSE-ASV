#!/usr/bin/env bash
# Сценарій для захисту лаби 4 (Git Bash): HIT/MISS, інвалідація, fallback при падінні Redis.
BASE="${BASE:-http://localhost:8080}"
HDR="$(mktemp)"; BODY="$(mktemp)"

call() { # METHOD PATH [JSON]
  local args=(-X "$1" -H 'Content-Type: application/json')
  [ -n "$3" ] && args+=(-d "$3")
  local out code t
  out=$(curl -s -o "$BODY" -D "$HDR" --max-time 15 -w '%{http_code} %{time_total}' "${args[@]}" "$BASE$2")
  code="${out%% *}"; t="${out##* }"
  printf '%-7s %-52s HTTP %s  X-Cache=%-6s  inst=%-10s  inv=%-40s  %.0f ms\n' \
    "$1" "$2" "$code" \
    "$(grep -i '^x-cache:' "$HDR" | awk '{print $2}' | tr -d '\r')" \
    "$(grep -i '^x-instance-id:' "$HDR" | awk '{print $2}' | tr -d '\r')" \
    "$(grep -i '^x-cache-invalidated:' "$HDR" | awk '{print $2}' | tr -d '\r')" \
    "$(awk -v t="$t" 'BEGIN{print t*1000}')"
}

echo "=== 1. Cache-Aside: MISS -> HIT (кеш спільний, інстанси можуть різнитись) ==="
docker exec redis redis-cli FLUSHALL >/dev/null
call GET /api/Companies/GetAll
call GET /api/Companies/GetAll
call GET /api/Companies/GetAll

echo; echo "=== 2. Інвалідація при мутаціях ==="
STAMP=$(date +%s)
call POST /api/Companies/Create "{\"name\":\"Demo Co\",\"email\":\"demo-$STAMP@example.com\",\"address\":\"Demo street 1\"}"
ID=$(tr -d '"' < "$BODY")
echo "  створено id=$ID"
call GET /api/Companies/GetAll            # MISS: список скинуто, свіжі дані
call GET /api/Companies/GetAll            # HIT
call GET "/api/Companies/GetById/$ID"     # MISS
call GET "/api/Companies/GetById/$ID"     # HIT
call PUT /api/Companies/Update "{\"id\":\"$ID\",\"name\":\"Demo Co UPDATED\",\"email\":\"demo-$STAMP@example.com\",\"address\":\"Demo street 2\"}"
call GET "/api/Companies/GetById/$ID"     # MISS з НОВИМИ даними
echo "  тіло: $(head -c 200 "$BODY")"
call GET "/api/Companies/GetById/$ID"     # HIT

echo; echo "=== 3. Fallback: зупиняємо Redis ==="
docker stop redis >/dev/null && echo ">>> redis STOPPED"
call GET /api/Companies/GetAll            # перший запит може бути повільнішим (таймаут Redis)
call GET /api/Companies/GetAll            # BYPASS: прямо з БД, швидко (короткозамикач)
call GET "/api/Companies/GetById/$ID"
call DELETE "/api/Companies/Delete/$ID"   # запис працює, інвалідація = FAILED

echo; echo ">>> redis START"; docker start redis >/dev/null
echo "    чекаємо, поки короткозамикач закриється (12 с)..."; sleep 12
call GET /api/Companies/GetAll            # MISS (Redis порожній, бо без персистентності)
call GET /api/Companies/GetAll            # HIT
rm -f "$HDR" "$BODY"
