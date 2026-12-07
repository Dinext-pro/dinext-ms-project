#!/usr/bin/env bash
set -euo pipefail
umask 077

stage_dir="$(mktemp -d)"
scope="msp-ci-$$"
test_site="msproject.test"
test_port="${DINEXT_MSP_TEST_PORT:-8771}"
root="$(git rev-parse --show-toplevel)"
cleanup() {
    docker rm -f -v "${scope}-bench" "${scope}-db" "${scope}-redis" >/dev/null 2>&1 || true
    docker network rm "$scope" >/dev/null 2>&1 || true
    rm -rf "$stage_dir"
}

# All services and data belong to this run. The HTTP endpoint binds to loopback.
docker network create "$scope" >/dev/null
trap cleanup EXIT
export DINEXT_MSP_DB_HOST="${scope}-db" DINEXT_MSP_REDIS_HOST="${scope}-redis"
export DINEXT_MSP_BROWSER_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24) + "Aa1!")')"
export MARIADB_ROOT_PASSWORD="$(python3 -c 'import secrets; print(secrets.token_hex(24))')"
docker run -d --name "${scope}-db" --network "$scope" --env MARIADB_ROOT_PASSWORD mariadb:10.6 \
    --character-set-server=utf8mb4 --collation-server=utf8mb4_unicode_ci >/dev/null
docker run -d --name "${scope}-redis" --network "$scope" redis:7-alpine >/dev/null
ready=false
for _ in $(seq 1 45); do
    if docker exec "${scope}-db" mariadb-admin ping --protocol=tcp --silent >/dev/null 2>&1; then
        ready=true
        break
    fi
    sleep 2
done
test "$ready" = true

cd "$root"
python3 -m build --wheel --outdir "$stage_dir"
test_wheels=("$stage_dir"/*.whl)
test "${#test_wheels[@]}" -eq 1
test -f "${test_wheels[0]}"
wheel_name="$(basename "${test_wheels[0]}")"
docker run -d --name "${scope}-bench" --network "$scope" -p "127.0.0.1:$test_port:8000" \
    --env MARIADB_ROOT_PASSWORD --env DINEXT_MSP_DB_HOST --env DINEXT_MSP_REDIS_HOST \
    --env DINEXT_MSP_BROWSER_PASSWORD --mount "type=bind,source=$root,target=/mnt/msproject,readonly" \
    --entrypoint bash frappe/erpnext:v15.107.0 -lc 'sleep infinity' >/dev/null
docker cp "${test_wheels[0]}" "${scope}-bench:/tmp/"
docker exec --env "DINEXT_MSP_TEST_WHEEL=$wheel_name" "${scope}-bench" bash -lc '
    set -e
    cd /home/frappe/frappe-bench
    bench set-config -g redis_cache "redis://$DINEXT_MSP_REDIS_HOST:6379"
    bench set-config -g redis_queue "redis://$DINEXT_MSP_REDIS_HOST:6379"
    bench set-config -g redis_socketio "redis://$DINEXT_MSP_REDIS_HOST:6379"
    bench new-site msproject.test --db-host "$DINEXT_MSP_DB_HOST" --db-root-password "$MARIADB_ROOT_PASSWORD" \
        --admin-password "$DINEXT_MSP_BROWSER_PASSWORD" --install-app erpnext --no-mariadb-socket
    ln -s /mnt/msproject apps/dinext_msproject
    printf "\ndinext_msproject\n" >> sites/apps.txt
    env/bin/pip --disable-pip-version-check install --no-index --no-deps "/tmp/$DINEXT_MSP_TEST_WHEEL"
    bench --site msproject.test install-app dinext_msproject
    bench --site msproject.test set-config allow_tests true
    node_paths=(/home/frappe/.nvm/versions/node/*/bin)
    export PATH="${node_paths[0]}:$PATH"
    bench build --production --apps frappe,erpnext --force
'
docker exec -w /home/frappe/frappe-bench/sites "${scope}-bench" \
    ../env/bin/python /mnt/msproject/tests/bench/check_replay.py --site "$test_site"
docker exec -w /home/frappe/frappe-bench/sites "${scope}-bench" \
    ../env/bin/python /mnt/msproject/tests/bench/seed_browser.py --site "$test_site" > "$stage_dir/fixture.json"
docker exec -d "${scope}-bench" bash -lc 'cd /home/frappe/frappe-bench && bench --site msproject.test serve --port 8000 --noreload'

export CYPRESS_BASE_URL="http://127.0.0.1:$test_port"
export CYPRESS_project="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["project"])' "$stage_dir/fixture.json")"
export CYPRESS_receipt="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["receipt"])' "$stage_dir/fixture.json")"
export CYPRESS_password="$DINEXT_MSP_BROWSER_PASSWORD"
ready=false
for _ in $(seq 1 30); do
    if curl --fail --silent "$CYPRESS_BASE_URL/api/method/ping" >/dev/null; then
        ready=true
        break
    fi
    sleep 2
done
test "$ready" = true
npm exec --yes --package cypress@14.5.4 -- cypress run --browser "${DINEXT_MSP_CYPRESS_BROWSER:-electron}" \
    --reporter junit --reporter-options 'mochaFile=TestResults/cypress-[hash].xml,toConsole=true'
