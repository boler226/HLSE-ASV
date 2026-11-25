#!/usr/bin/env bash
# Cold (MISS) vs Hot (HIT) latency для GetAll (Git Bash).
# Перед кожним холодним запитом очищається Redis (FLUSHALL).
# Використання: ./script/cache-latency.sh      (змінні: URL, ROUNDS, HOT)
URL="${URL:-http://localhost:8080/api/Companies/GetAll}"
ROUNDS="${ROUNDS:-10}"
HOT="${HOT:-20}"
HDR="$(mktemp)"

req()  { curl -s -o /dev/null -D "$HDR" -w '%{time_total}' "$URL"; }
hdr()  { grep -i "^$1:" "$HDR" | awk '{print $2}' | tr -d '\r'; }
stats() { printf '%s\n' "$@" | sort -n | awk '{a[NR]=$1; s+=$1}
  END{printf "avg=%.1f ms  median=%.1f ms  min=%.1f ms  max=%.1f ms  (n=%d)\n", s/NR*1000, a[int((NR+1)/2)]*1000, a[1]*1000, a[NR]*1000, NR}'; }

cold=(); hot=()
for r in $(seq 1 "$ROUNDS"); do
  docker exec redis redis-cli FLUSHALL >/dev/null
  t=$(req); cold+=("$t")
  echo "round $r: cold -> X-Cache=$(hdr x-cache) inst=$(hdr x-instance-id) ${t}s"
  for _ in $(seq 1 "$HOT"); do t=$(req); hot+=("$t"); done
  echo "          hot  -> X-Cache=$(hdr x-cache) inst=$(hdr x-instance-id) last=${t}s"
done
rm -f "$HDR"

echo; echo "COLD (Cache MISS, БД):  $(stats "${cold[@]}")"
echo   "HOT  (Cache HIT, Redis): $(stats "${hot[@]}")"
