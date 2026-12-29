#!/usr/bin/env bash
# Installs dist/Misc.Conciar.zip in a real nopCommerce and uses it against a pretended Conciar
# (tests/conciar.py). Needs Docker. Usage: tests/smoke.sh <nopCommerce version> [postgres|mysql|sqlserver] [rentals|goods]
#   scripts/build.sh v0.0.0 && tests/smoke.sh 5.00.2
set -euo pipefail

cd "$(dirname "$0")/.."
version="${1:?Usage: tests/smoke.sh 5.00.2 [postgres|mysql|sqlserver] [rentals|goods]}"
test="${3:-rentals}"
[ -f "tests/$test.py" ] || { echo "Which test?" >&2; exit 1; }
name="conciar-nop-smoke-$$"
clean() {
    code=$?
    [ "$code" = 0 ] || docker logs "$name-shop" 2>&1 | grep -A8 -E '^(fail|crit)|onciar.*xception' | tail -30 | cut -c1-300 || true
    docker rm -fv "$name-shop" "$name-conciar" "$name-database" >/dev/null 2>&1 || true
    docker network rm "$name" >/dev/null 2>&1 || true
}
trap clean EXIT
docker network create "$name" >/dev/null
first=(--oom-score-adj 1000) # When memory runs out, these go first, not something else on this computer.

database() { docker run -d "${first[@]}" --name "$name-database" --network "$name" --network-alias database "$@" >/dev/null; }
case "${2:-postgres}" in
    postgres) provider=PostgreSQL user=postgres; database -e POSTGRES_PASSWORD=Local-test-1 --tmpfs /var/lib/postgresql/data postgres:17-alpine ;;
    mysql) provider=MySql user=root; database -e MYSQL_ROOT_PASSWORD=Local-test-1 --tmpfs /var/lib/mysql mysql:8.4 ;;
    sqlserver) provider=SqlServer user=sa; database -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=Local-test-1 mcr.microsoft.com/mssql/server:2022-latest ;;
    *) echo "Which database?" >&2; exit 1 ;;
esac
docker run -d "${first[@]}" --name "$name-conciar" --network "$name" --network-alias conciar.test -v "$PWD/tests":/tests:ro python:3-alpine python /tests/conciar.py >/dev/null
# Only then the shop: an installation that can't reach its database can't be tried again in the same process.
for _ in $(seq 90); do
    case "$provider" in
        PostgreSQL) docker exec "$name-database" pg_isready -q -h 127.0.0.1 && break ;;
        MySql) docker exec "$name-database" mysqladmin ping -h 127.0.0.1 -u root -pLocal-test-1 >/dev/null 2>&1 && break ;;
        SqlServer) docker logs "$name-database" 2>&1 | grep -q "Recovery is complete" && break ;;
    esac
    sleep 1
done
# nopCommerce stops itself after installing something and expects to be started again.
docker run -d "${first[@]}" --name "$name-shop" --network "$name" --network-alias shop.test --restart always \
    -e CONCIAR_API_URL=http://conciar.test:8095 "nopcommerceteam/nopcommerce:$version" >/dev/null

docker run --rm --network "$name" -v "$PWD/tests":/tests:ro -v "$PWD/dist":/dist:ro -e PYTHONDONTWRITEBYTECODE=1 ${SOFT:+-e SOFT=1} python:3-alpine \
    python "/tests/$test.py" "$provider" "$user"
