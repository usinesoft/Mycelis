#!/usr/bin/env bash
# Mycelis cache against Redis on one Linux server: 3 Mycelis nodes, and a Redis primary with 2 replicas, each in turn,
# with the load client on the same machine. Servers and client are pinned to separate CPUs (taskset), so the client
# does not take the servers' cores. Rounds alternate the targets; the outputs, memory and disk use, and the machine's
# description go to a results folder.
#
# Unpack the bundle made by make-bundle.ps1 (server/ = the Native AOT mycelis-cache-server, bench/ = the
# self-contained load client, no .NET needed), then:
#
#   bash bench.sh                      # 1M items, 3 keys, 2 rounds, persistence to the OS (no fsync)
#   bash bench.sh --items 20000000 --keys 2 --mode os --rounds 2
#   bash bench.sh --targets redis --replica-reads
#
# Options:
#   --items N          items loaded (default 1000000)
#   --keys 2|3         keys per item (default 3)
#   --seconds N        duration of each run (default 10)
#   --concurrency N    requests in flight (default 64)
#   --rounds N         rounds; each runs every target, in alternating order (default 2)
#   --targets "a b"    mycelis and/or redis (default "mycelis redis")
#   --mode M           persistence, the same for both:
#                        memory  Mycelis: --Mesh:DataDirectory= (nothing on disk); Redis: no AOF, no RDB
#                        os      Mycelis: mapped files, --Cache:FlushToDisk=false; Redis: AOF, appendfsync no (default)
#                        disk    Mycelis: --Cache:FlushToDisk=true; Redis: AOF, appendfsync always
#   --replica-reads    gets and queries from every copy (Mycelis: spread over the nodes; Redis: replicas preferred)
#   --feed             Mycelis: load by one streamed feed instead of batches of puts (Redis always loads by batches)
#   --client-cpus L    CPUs of the load client, a taskset list (default: the last quarter)
#   --server-cpus L    CPUs of the servers (default: the others)
#   --work DIR         where the data goes (default ./work; its contents are deleted between runs)
#   --redis-bin DIR    folder of a redis-server (and redis-cli) to use, such as one built from source
#   --no-install       do not install Redis when it is missing
#
# Redis 7 or later is needed (EVAL_RO). The script uses, in order: --redis-bin, redis-server on the PATH,
# ./redis/bin next to this script, ~/mycelis-bench/redis/bin; else it installs Redis from packages.redis.io (sudo).
# Its own instances use ports 7379-7381 (an existing service on 6379 is left alone); Mycelis uses 6310-6312 and
# 5310-5312.

set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
items=1000000 keys=3 seconds=10 concurrency=64 rounds=2 targets="mycelis redis" mode=os
replica_reads="" feed="" client_cpus="" server_cpus="" work="$here/work" install=1 redis_bin=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --items) items=$2; shift 2 ;;
    --keys) keys=$2; shift 2 ;;
    --seconds) seconds=$2; shift 2 ;;
    --concurrency) concurrency=$2; shift 2 ;;
    --rounds) rounds=$2; shift 2 ;;
    --targets) targets=$2; shift 2 ;;
    --mode) mode=$2; shift 2 ;;
    --replica-reads) replica_reads="--replica-reads"; shift ;;
    --feed) feed="--feed"; shift ;;
    --client-cpus) client_cpus=$2; shift 2 ;;
    --server-cpus) server_cpus=$2; shift 2 ;;
    --work) work=$2; shift 2 ;;
    --redis-bin) redis_bin=$2; shift 2 ;;
    --no-install) install=0; shift ;;
    -h|--help) sed -n '2,/^$/p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown option $1 (--help lists them)" >&2; exit 2 ;;
  esac
done

case "$mode" in memory|os|disk) ;; *) echo "--mode is memory, os or disk" >&2; exit 2 ;; esac

server_exe="$here/server/mycelis-cache-server"
bench_exe="$here/bench/Mycelis.Cache.Benchmark"
for exe in "$server_exe" "$bench_exe"; do
  [[ -f "$exe" ]] || { echo "Missing $exe: unpack the whole bundle next to this script." >&2; exit 1; }
  chmod +x "$exe" # tar from Windows keeps no modes
done

# ---- CPUs: the client on the last quarter, the servers on the rest ----
cpus=$(nproc)
if [[ -z "$client_cpus" ]]; then
  client_count=$(( cpus / 4 > 0 ? cpus / 4 : 1 ))
  client_cpus="$(( cpus - client_count ))-$(( cpus - 1 ))"
  [[ -z "$server_cpus" ]] && server_cpus="0-$(( cpus - client_count - 1 ))"
fi
[[ -z "$server_cpus" ]] && server_cpus="0-$(( cpus - 1 ))"

# ---- Redis ----
redis_major() { redis-server --version 2>/dev/null | sed -n 's/.*v=\([0-9]*\)\..*/\1/p'; }
redis_ok() { command -v redis-server >/dev/null && (( $(redis_major || echo 0) >= 7 )); }
if [[ -n "$redis_bin" ]]; then
  [[ -x "$redis_bin/redis-server" ]] || { echo "--redis-bin: no redis-server in $redis_bin" >&2; exit 2; }
  export PATH="$redis_bin:$PATH"
fi
if [[ "$targets" == *redis* ]] && ! redis_ok; then
  for dir in "$here/redis/bin" "$HOME/mycelis-bench/redis/bin"; do
    if [[ -x "$dir/redis-server" ]]; then
      export PATH="$dir:$PATH"
      redis_ok && { echo "Using Redis from $dir"; break; }
    fi
  done
fi
if [[ "$targets" == *redis* ]] && ! redis_ok; then
  if (( ! install )); then
    echo "redis-server 7 or later is needed (EVAL_RO): give its folder with --redis-bin, install it, or drop --no-install." >&2; exit 1
  fi
  echo "Installing Redis from packages.redis.io (sudo)..."
  sudo apt-get update -q
  sudo apt-get install -y -q lsb-release curl gpg
  # Downloaded first: piped straight into gpg, a refused download (some hosts get HTTP 403) showed only as
  # "gpg: no valid OpenPGP data found".
  if ! key=$(curl -fsSL https://packages.redis.io/gpg); then
    echo "Could not download the Redis signing key from packages.redis.io (see the curl error above)." >&2
    echo "Build Redis from source (https://github.com/redis/redis, make) and pass its src folder with --redis-bin." >&2
    exit 1
  fi
  printf '%s\n' "$key" | sudo gpg --yes --dearmor -o /usr/share/keyrings/redis-archive-keyring.gpg
  echo "deb [signed-by=/usr/share/keyrings/redis-archive-keyring.gpg] https://packages.redis.io/deb $(lsb_release -cs) main" \
    | sudo tee /etc/apt/sources.list.d/redis.list >/dev/null
  sudo apt-get update -q
  sudo apt-get install -y -q redis
fi

results="$here/results-$(date +%Y%m%d-%H%M%S)"
mkdir -p "$results" "$work"
pids=()

cleanup() {
  for pid in "${pids[@]:-}"; do
    [[ -n "$pid" ]] && kill "$pid" 2>/dev/null || true
  done
  wait 2>/dev/null || true
  pids=()
}
trap cleanup EXIT INT TERM

# ---- Machine ----
{
  echo "# Machine"; echo
  echo '```'
  date -Is; uname -a; grep PRETTY_NAME /etc/os-release || true
  lscpu | grep -E 'Model name|^CPU\(s\)|Thread|Core|Socket|NUMA node\(s\)|MHz' || true
  free -g
  df -h "$work" | tail -1
  command -v redis-server >/dev/null && redis-server --version || true
  echo "server CPUs: $server_cpus, client CPUs: $client_cpus"
  echo "items $items, keys $keys, seconds $seconds, concurrency $concurrency, mode $mode ${replica_reads} ${feed}"
  echo '```'
} > "$results/machine.md"
cat "$results/machine.md"

# Resident memory (MB) of the given processes, and the size (MB) of the data folder.
usage() {
  local total=0 pid rss
  for pid in "$@"; do
    rss=$(ps -o rss= -p "$pid" 2>/dev/null || echo 0)
    echo -n "$(( rss / 1024 )) MB, "
    total=$(( total + rss / 1024 ))
  done
  echo "total ${total} MB resident; data $(du -sm "$work" | cut -f1) MB on disk"
}

wait_for() { # command, timeout seconds, what
  local deadline=$(( SECONDS + $2 ))
  until eval "$1" >/dev/null 2>&1; do
    (( SECONDS < deadline )) || { echo "Timed out waiting for $3" >&2; return 1; }
    sleep 0.5
  done
}

run_mycelis() {
  local out=$1 data_args inventory=() i
  rm -rf "${work:?}"/*
  case "$mode" in
    memory) data_args=(--Mesh:DataDirectory=) ;;
    os) data_args=(--Mesh:DataDirectory="$work/mycelis" --Cache:FlushToDisk=false) ;;
    disk) data_args=(--Mesh:DataDirectory="$work/mycelis" --Cache:FlushToDisk=true) ;;
  esac
  for i in 0 1 2; do inventory+=(--Mesh:Nodes:$i:Host=127.0.0.1 --Mesh:Nodes:$i:Port=$(( 6310 + i ))); done
  for i in 0 1 2; do
    taskset -c "$server_cpus" "$server_exe" --Urls=http://127.0.0.1:$(( 5310 + i )) --Mesh:Host=127.0.0.1 --Mesh:Port=$(( 6310 + i )) \
      "${data_args[@]}" --Cache:Keys="$keys" --Logging:LogLevel:Default=Warning "${inventory[@]}" > "$results/mycelis-node$i.log" 2>&1 &
    pids+=($!)
  done
  for i in 0 1 2; do wait_for "curl -sf http://127.0.0.1:$(( 5310 + i ))/api/health" 30 "node $i"; done
  sleep 4 # startup grace and election
  taskset -c "$client_cpus" "$bench_exe" --target mycelis --keys "$keys" --items "$items" --seconds "$seconds" --concurrency "$concurrency" \
    $replica_reads $feed --endpoints 127.0.0.1:6310,127.0.0.1:6311,127.0.0.1:6312 | tee "$out"
  { echo; echo "Memory: $(usage "${pids[@]}")"; } | tee -a "$out"
  cleanup
}

run_redis() {
  local out=$1 persistence port
  rm -rf "${work:?}"/*
  case "$mode" in
    memory) persistence=(--appendonly no) ;;
    os) persistence=(--appendonly yes --appendfsync no) ;;
    disk) persistence=(--appendonly yes --appendfsync always) ;;
  esac
  for port in 7379 7380 7381; do
    mkdir -p "$work/redis-$port"
    local replica=()
    [[ $port != 7379 ]] && replica=(--replicaof 127.0.0.1 7379)
    taskset -c "$server_cpus" redis-server --port "$port" --bind 127.0.0.1 --protected-mode no --dir "$work/redis-$port" \
      --save "" "${persistence[@]}" --daemonize no "${replica[@]}" > "$results/redis-$port.log" 2>&1 &
    pids+=($!)
  done
  wait_for "redis-cli -p 7379 info replication | grep -q 'connected_slaves:2'" 30 "the Redis replicas"
  for port in 7380 7381; do
    wait_for "redis-cli -p $port info replication | grep -q 'master_link_status:up'" 60 "the first sync of the replica on $port"
  done
  taskset -c "$client_cpus" "$bench_exe" --target redis --redis-wait 1 --items "$items" --seconds "$seconds" --concurrency "$concurrency" \
    $replica_reads --endpoints 127.0.0.1:7379,127.0.0.1:7380,127.0.0.1:7381 | tee "$out"
  { echo; echo "Memory: $(usage "${pids[@]}")"; } | tee -a "$out"
  for port in 7379 7380 7381; do redis-cli -p "$port" shutdown nosave >/dev/null 2>&1 || true; done
  cleanup
}

read -r -a order <<< "$targets"
for (( round = 1; round <= rounds; round++ )); do
  # Alternate the order, so neither target always runs on a warmer (or more fragmented) machine.
  run_order=("${order[@]}")
  if (( round % 2 == 0 )); then
    run_order=(); for (( i = ${#order[@]} - 1; i >= 0; i-- )); do run_order+=("${order[i]}"); done
  fi

  for target in "${run_order[@]}"; do
    echo; echo "== round $round: $target =="
    "run_$target" "$results/round$round-$target.md"
  done
done

rm -rf "${work:?}"/*
{ cat "$results/machine.md"; for f in "$results"/round*.md; do echo; echo "## $(basename "$f" .md)"; echo; cat "$f"; done; } > "$results/summary.md"
echo; echo "Results: $results/summary.md"
