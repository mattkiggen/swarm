#include "sqlite3.h"

/* Stubs for optional encryption / Windows-only symbols declared by SQLitePCLRaw.provider.e_sqlite3
   so Native AOT DirectPInvoke static linking succeeds cleanly on all platforms. */
int sqlite3_key(sqlite3 *db, const void *pKey, int nKey) {
    (void)db;
    (void)pKey;
    (void)nKey;
    return SQLITE_ERROR;
}

int sqlite3_key_v2(sqlite3 *db, const char *zDbName, const void *pKey, int nKey) {
    (void)db;
    (void)zDbName;
    (void)pKey;
    (void)nKey;
    return SQLITE_ERROR;
}

int sqlite3_rekey(sqlite3 *db, const void *pKey, int nKey) {
    (void)db;
    (void)pKey;
    (void)nKey;
    return SQLITE_ERROR;
}

int sqlite3_rekey_v2(sqlite3 *db, const char *zDbName, const void *pKey, int nKey) {
    (void)db;
    (void)zDbName;
    (void)pKey;
    (void)nKey;
    return SQLITE_ERROR;
}

#ifndef _WIN32
int sqlite3_win32_set_directory(unsigned long type, void *zValue) {
    (void)type;
    (void)zValue;
    return SQLITE_ERROR;
}
#endif
