import contextlib
from datetime import datetime
import json
import logging
import os
import sqlite3
import threading

from pywebpush import webpush, WebPushException

log = logging.getLogger('dashboard.notifications.webpush')


class WebPushChannel:
    MAX_SUBSCRIPTIONS = 200

    def __init__(self, vapid_private_key, vapid_claims, db_path=None):
        # If it's a file path, read the PEM content
        if os.path.isfile(vapid_private_key):
            with open(vapid_private_key, 'r') as f:
                self.vapid_private_key = f.read()
        else:
            self.vapid_private_key = vapid_private_key
        self.vapid_claims = vapid_claims
        self.db_path = db_path
        self.subscriptions = []  # list of subscription_info dicts
        self._lock = threading.Lock()
        if self.db_path:
            self._init_db()

    @contextlib.contextmanager
    def _connect(self):
        conn = sqlite3.connect(self.db_path, timeout=5)
        try:
            with conn:
                yield conn
        finally:
            conn.close()

    def _init_db(self):
        try:
            parent = os.path.dirname(self.db_path)
            if parent:
                os.makedirs(parent, mode=0o700, exist_ok=True)
            with self._connect() as conn:
                conn.execute("""CREATE TABLE IF NOT EXISTS push_subscriptions (
                    endpoint TEXT PRIMARY KEY,
                    subscription_json TEXT NOT NULL,
                    created_at TEXT NOT NULL
                )""")
                rows = conn.execute(
                    "SELECT subscription_json FROM push_subscriptions ORDER BY created_at"
                ).fetchall()
            loaded = []
            for (raw,) in rows:
                try:
                    loaded.append(json.loads(raw))
                except ValueError:
                    pass
            self.subscriptions = loaded[-self.MAX_SUBSCRIPTIONS:]
        except Exception as e:
            log.warning("WebPush SQLite init failed (%s); falling back to memory only", e)
            self.db_path = None

    def _persist_add(self, subscription_info):
        if not self.db_path:
            return
        try:
            with self._connect() as conn:
                conn.execute(
                    "INSERT OR REPLACE INTO push_subscriptions (endpoint, subscription_json, created_at) VALUES (?, ?, ?)",
                    (subscription_info.get('endpoint', ''), json.dumps(subscription_info), datetime.now().isoformat()),
                )
        except Exception as e:
            log.warning("WebPush SQLite save failed: %s", e)

    def _persist_remove(self, endpoints):
        if not self.db_path or not endpoints:
            return
        try:
            with self._connect() as conn:
                conn.executemany(
                    "DELETE FROM push_subscriptions WHERE endpoint = ?",
                    [(ep,) for ep in endpoints],
                )
        except Exception as e:
            log.warning("WebPush SQLite delete failed: %s", e)

    def add_subscription(self, subscription_info):
        evicted = None
        with self._lock:
            # Avoid duplicates by endpoint
            for s in self.subscriptions:
                if s.get('endpoint') == subscription_info.get('endpoint'):
                    return
            if len(self.subscriptions) >= self.MAX_SUBSCRIPTIONS:
                evicted = self.subscriptions.pop(0).get('endpoint')
            self.subscriptions.append(subscription_info)
        if evicted:
            self._persist_remove([evicted])
        self._persist_add(subscription_info)

    def remove_subscription(self, endpoint):
        with self._lock:
            self.subscriptions = [s for s in self.subscriptions
                                  if s.get('endpoint') != endpoint]
        self._persist_remove([endpoint])

    def send(self, title, body, level):
        payload = json.dumps({'title': title, 'body': body, 'level': level})
        expired = []

        with self._lock:
            subs = list(self.subscriptions)

        for sub in subs:
            try:
                webpush(
                    subscription_info=sub,
                    data=payload,
                    vapid_private_key=self.vapid_private_key,
                    vapid_claims=self.vapid_claims,
                    timeout=10,
                )
            except WebPushException as e:
                if hasattr(e, 'response') and e.response is not None:
                    status = e.response.status_code
                    if status in (404, 410):
                        expired.append(sub.get('endpoint'))
                else:
                    log.warning("WebPush error: %s", e)
            except Exception as e:
                log.warning("WebPush error: %s", e)

        if expired:
            with self._lock:
                self.subscriptions = [s for s in self.subscriptions
                                      if s.get('endpoint') not in expired]
            self._persist_remove(expired)
