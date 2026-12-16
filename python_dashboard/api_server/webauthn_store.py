"""WebAuthn credential storage in SQLite.

The database lives in DASHBOARD_DATA_DIR (default: ./data next to this file), which must be
writable by the service user and must not be served or committed.
"""

import contextlib
import json
import os
import sqlite3
import threading

DATA_DIR = os.environ.get('DASHBOARD_DATA_DIR') or os.path.join(os.path.dirname(__file__), 'data')
DB_FILE = os.path.join(DATA_DIR, 'webauthn.sqlite3')
LEGACY_JSON_FILE = os.path.join(os.path.dirname(__file__), 'webauthn_credentials.json')

_lock = threading.Lock()
_initialized = False


@contextlib.contextmanager
def _connect():
    conn = sqlite3.connect(DB_FILE, timeout=5)
    conn.row_factory = sqlite3.Row
    try:
        with conn:
            yield conn
    finally:
        conn.close()


def _init():
    """Create the table on first use and import the old JSON file once, if there is one."""
    global _initialized
    if _initialized:
        return
    with _lock:
        if _initialized:
            return
        os.makedirs(DATA_DIR, mode=0o700, exist_ok=True)
        with _connect() as conn:
            conn.execute("""CREATE TABLE IF NOT EXISTS credentials (
                credential_id TEXT PRIMARY KEY,
                public_key    TEXT NOT NULL,
                sign_count    INTEGER NOT NULL DEFAULT 0,
                user_id       TEXT NOT NULL,
                username      TEXT NOT NULL
            )""")
            empty = conn.execute("SELECT COUNT(*) FROM credentials").fetchone()[0] == 0
            if empty and os.path.exists(LEGACY_JSON_FILE):
                try:
                    with open(LEGACY_JSON_FILE, 'r') as f:
                        legacy = json.load(f).get('credentials', [])
                    conn.executemany(
                        "INSERT OR IGNORE INTO credentials VALUES (?, ?, ?, ?, ?)",
                        [(c['credential_id'], c['public_key'], c.get('sign_count', 0),
                          c['user_id'], c['username']) for c in legacy])
                except (OSError, ValueError, KeyError) as e:
                    print(f"webauthn_store: could not import {LEGACY_JSON_FILE}: {e}")
        _initialized = True


def save_credential(credential_id, public_key, sign_count, user_id, username):
    _init()
    with _connect() as conn:
        conn.execute("INSERT INTO credentials VALUES (?, ?, ?, ?, ?)",
                     (credential_id, public_key, sign_count, user_id, username))


def get_credentials_for_user(username):
    _init()
    with _connect() as conn:
        rows = conn.execute("SELECT * FROM credentials WHERE username = ?", (username,)).fetchall()
    return [dict(r) for r in rows]


def get_credential_by_id(credential_id):
    _init()
    with _connect() as conn:
        row = conn.execute("SELECT * FROM credentials WHERE credential_id = ?", (credential_id,)).fetchone()
    return dict(row) if row else None


def update_sign_count(credential_id, new_count):
    _init()
    with _connect() as conn:
        conn.execute("UPDATE credentials SET sign_count = ? WHERE credential_id = ?",
                     (new_count, credential_id))


def delete_credentials_for_user(username):
    _init()
    with _connect() as conn:
        conn.execute("DELETE FROM credentials WHERE username = ?", (username,))
