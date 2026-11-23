#!/usr/bin/env bash
set -euo pipefail
umask 077

export TZ="Asia/Ho_Chi_Minh"

CONTAINER_NAME="${CONTAINER_NAME:-printwork-server}"
BACKUP_DIR="${BACKUP_DIR:-/volume1/Setup/PrintWork/backup}"
RETENTION_COUNT="${RETENTION_COUNT:-14}"
if ! [[ "${RETENTION_COUNT}" =~ ^[1-9][0-9]*$ ]]; then
  echo "Invalid RETENTION_COUNT: ${RETENTION_COUNT}" >&2
  exit 1
fi

DATE_STAMP="$(date +%Y%m%d)"
TARGET_FILE="printwork-${DATE_STAMP}.db"
HOST_BACKUP_PATH="${BACKUP_DIR}/${TARGET_FILE}"
CONTAINER_BACKUP_PATH="/backup/${TARGET_FILE}"

mkdir -p "${BACKUP_DIR}"
chmod 750 "${BACKUP_DIR}" || true
docker exec "${CONTAINER_NAME}" sqlite3 /data/printwork.db ".backup '${CONTAINER_BACKUP_PATH}'"

if [ ! -s "${HOST_BACKUP_PATH}" ]; then
  echo "Backup failed or produced empty file: ${HOST_BACKUP_PATH}" >&2
  exit 1
fi

integrity="$(docker exec "${CONTAINER_NAME}" sqlite3 "${CONTAINER_BACKUP_PATH}" "PRAGMA quick_check;" | tr -d '\r\n')"
if [ "${integrity}" != "ok" ]; then
  echo "Backup integrity check failed: ${integrity}" >&2
  exit 1
fi

chmod 600 "${HOST_BACKUP_PATH}" || true

mapfile -t backups < <(ls -1t "${BACKUP_DIR}"/printwork-*.db 2>/dev/null || true)
if [ "${#backups[@]}" -gt "${RETENTION_COUNT}" ]; then
  for old_file in "${backups[@]:${RETENTION_COUNT}}"; do
    rm -f -- "${old_file}"
  done
fi

echo "Backup completed: ${HOST_BACKUP_PATH}"
