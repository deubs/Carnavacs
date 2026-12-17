import os

# The server runs under eventlet. Its blocking calls (requests to the C# API, the Quentro
# websocket, sleeps in the monitor threads) only cooperate with the event loop when the standard
# library is patched, and that has to happen before anything else is imported.
ASYNC_MODE = os.environ.get('DASHBOARD_ASYNC_MODE', 'eventlet')
if ASYNC_MODE == 'eventlet':
    import eventlet
    eventlet.monkey_patch()

from flask import Flask, jsonify, request, render_template, session, redirect, url_for
from flask_socketio import SocketIO, emit, join_room, leave_room
from werkzeug.middleware.proxy_fix import ProxyFix
from functools import wraps
from dotenv import load_dotenv
from urllib.parse import urlparse
import requests
import hmac
import ipaddress
import json
import logging
import sys
from datetime import datetime, timedelta
import threading
import time
import psutil
import websocket as ws_client

from notifications import NotificationDispatcher
from notifications.channels.telegram import TelegramChannel
from notifications.channels.slack import SlackChannel
from notifications.channels.webpush import WebPushChannel

import base64
from webauthn import (
    generate_registration_options,
    verify_registration_response,
    generate_authentication_options,
    verify_authentication_response,
    options_to_json,
)
from webauthn.helpers.structs import (
    AuthenticatorSelectionCriteria,
    PublicKeyCredentialDescriptor,
    ResidentKeyRequirement,
    UserVerificationRequirement,
)
load_dotenv()

import webauthn_store

logging.basicConfig(level=logging.INFO, format='%(asctime)s %(levelname)s %(name)s %(message)s')
log = logging.getLogger('dashboard')
audit = logging.getLogger('dashboard.audit')

# ============================================
# Required secrets
# ============================================

MIN_SECRET_LENGTH = 32


def _required_secret(name):
    """Read a secret from the environment. The server refuses to start without it:
    a missing or placeholder secret would silently open the dashboard."""
    value = os.environ.get(name, '').strip()
    if len(value) < MIN_SECRET_LENGTH or value.lower().startswith(('change-me', 'your_')):
        sys.exit(f"{name} is not set (or is a placeholder). Set a random value of at least "
                 f"{MIN_SECRET_LENGTH} characters, for example: "
                 f"python3 -c 'import secrets; print(secrets.token_urlsafe(48))'")
    if any(c.isspace() for c in value) or '#' in value:
        # Typical cause: "KEY=value   # comment" in a systemd EnvironmentFile, which keeps the comment.
        sys.exit(f"{name} contains spaces or '#'. Put comments on their own line in the env file.")
    return value


FLASK_SECRET_KEY = _required_secret('FLASK_SECRET_KEY')
# Key this server presents to the C# API (section ApiKeys in appsettings.json)
CARNAVAL_API_KEY = _required_secret('CARNAVAL_API_KEY')
# Key the turnstiles present to this server (X-Device-Key / Socket.IO auth)
DEVICE_API_KEY = _required_secret('DEVICE_API_KEY')
# Key the C# API presents when it posts ticket events (Dashboard:EventKey in appsettings.json)
API_EVENT_KEY = _required_secret('API_EVENT_KEY')

# ============================================
# External Notification Channels
# ============================================

_channels = []

_tg_token = os.environ.get('TELEGRAM_BOT_TOKEN')
_tg_chat = os.environ.get('TELEGRAM_CHAT_ID')
if _tg_token and _tg_chat:
    _channels.append(TelegramChannel(_tg_token, _tg_chat))

_slack_url = os.environ.get('SLACK_WEBHOOK_URL')
if _slack_url:
    _channels.append(SlackChannel(_slack_url))

_vapid_private = os.environ.get('VAPID_PRIVATE_KEY')
_vapid_public = os.environ.get('VAPID_PUBLIC_KEY', '')
_vapid_mailto = os.environ.get('VAPID_MAILTO', 'mailto:admin@example.com')
webpush_channel = None
if _vapid_private:
    webpush_channel = WebPushChannel(
        _vapid_private,
        {'sub': _vapid_mailto},
        db_path=os.path.join(webauthn_store.DATA_DIR, 'webpush.sqlite3'),
    )
    _channels.append(webpush_channel)

notify_dispatcher = NotificationDispatcher(_channels)

CARNAVAL_API_URL = os.environ.get('CARNAVAL_API_URL', 'http://192.168.40.101').rstrip('/')
API_TIMEOUT = 5
APP_START_TIME = datetime.now()

# Passkeys are bound to one site. Both values must be configured; they are never taken from the
# request, because an attacker's page would then be accepted as the relying party.
WEBAUTHN_RP_ID = os.environ.get('WEBAUTHN_RP_ID', '').strip() or None      # e.g. dashboard.example.com
WEBAUTHN_RP_NAME = os.environ.get('WEBAUTHN_RP_NAME', 'Carnaval del Pais')
WEBAUTHN_ORIGIN = os.environ.get('WEBAUTHN_ORIGIN', '').strip() or None    # e.g. https://dashboard.example.com
PASSKEYS_ENABLED = bool(WEBAUTHN_RP_ID and WEBAUTHN_ORIGIN)

# Roles (table Roles) allowed to send remote commands. Empty: every logged-in user.
COMMAND_ROLES = {r.strip().lower() for r in os.environ.get('DASHBOARD_COMMAND_ROLES', '').split(',') if r.strip()}

SESSION_HOURS = 12

app = Flask(__name__)
app.config.update(
    SECRET_KEY=FLASK_SECRET_KEY,
    SESSION_COOKIE_HTTPONLY=True,
    SESSION_COOKIE_SAMESITE='Lax',
    # Set DASHBOARD_HTTPS=1 once the site is served over TLS, so the cookie never travels in clear.
    SESSION_COOKIE_SECURE=os.environ.get('DASHBOARD_HTTPS', '0') == '1',
    PERMANENT_SESSION_LIFETIME=timedelta(hours=SESSION_HOURS),
    MAX_CONTENT_LENGTH=256 * 1024,
)
# The app listens on 127.0.0.1 behind nginx: trust exactly one proxy hop for client address,
# scheme and host. Set TRUSTED_PROXIES=0 when running without a proxy.
_proxies = int(os.environ.get('TRUSTED_PROXIES', '1'))
if _proxies > 0:
    app.wsgi_app = ProxyFix(app.wsgi_app, x_for=_proxies, x_proto=_proxies, x_host=_proxies)

socketio = SocketIO(app, async_mode=ASYNC_MODE)


_api_session = requests.Session()


def api_headers():
    return {'X-API-Key': CARNAVAL_API_KEY, 'Content-Type': 'application/json'}


def api_get(path, **kwargs):
    return _api_session.get(f"{CARNAVAL_API_URL}{path}", headers=api_headers(),
                            timeout=kwargs.pop('timeout', API_TIMEOUT), **kwargs)


def api_post(path, **kwargs):
    return _api_session.post(f"{CARNAVAL_API_URL}{path}", headers=api_headers(),
                             timeout=kwargs.pop('timeout', API_TIMEOUT), **kwargs)


# ============================================
# Site layout: turnstiles and monitored servers
# ============================================
# Built-in defaults describe the current venue. To change them without touching code, point
# DASHBOARD_SITE_FILE at a JSON file shaped like deploy/site.example.json.

DEFAULT_TURNSTILES = [
    ('tango01', '192.168.40.201'), ('tango02', '192.168.40.202'), ('tango03', '192.168.40.203'),
    ('tango04', '192.168.40.204'), ('tango05', '192.168.40.205'), ('tango06', '192.168.40.206'),
    ('tango07', '192.168.40.207'), ('tango08', '192.168.40.208'), ('tango09', '192.168.40.209'),
    ('tango10', '192.168.40.210'), ('tango11', '192.168.40.211'), ('tango12', '192.168.40.212'),
    ('tango13', '192.168.40.213'), ('raspibalizaproveedores', '192.168.40.214'),
    ('tango15', '192.168.40.215'), ('raspi16', '192.168.40.216'), ('raspi17', '192.168.40.217'),
    ('tango18', '192.168.40.218'), ('tango19', '192.168.40.219'), ('tango20', '192.168.40.220'),
    ('vehiculos', '192.168.40.221'), ('baliza-disca', '192.168.40.222'),
]

DEFAULT_SERVERS = [
    {'name': 'Server1', 'ip': '192.168.40.100', 'url': 'http://192.168.40.100/api/health', 'api_key': True},
    {'name': 'Server2', 'ip': '192.168.40.101', 'url': 'http://192.168.40.101/api/health', 'api_key': True},
    {'name': 'linjack', 'ip': '192.168.40.244', 'url': 'http://192.168.40.244/health'},
    {'name': 'qbox1', 'ip': '192.168.40.102', 'url': 'http://192.168.40.102:8080/'},
    {'name': 'qbox2', 'ip': '192.168.40.103', 'url': 'http://192.168.40.103:8080/'},
]


class SiteConfigError(ValueError):
    pass


def _site_text(entry, key, where):
    value = entry.get(key) if isinstance(entry, dict) else None
    if not isinstance(value, str) or not value.strip():
        raise SiteConfigError(f"{where}: '{key}' must be a non-empty string")
    return value.strip()


def parse_site_config(data):
    """Validate a site document. Returns (turnstile pairs, server dicts)."""
    if not isinstance(data, dict):
        raise SiteConfigError("top level must be an object")
    devices = data.get('turnstiles')
    if not isinstance(devices, list) or not devices:
        raise SiteConfigError("'turnstiles' must be a non-empty list")
    pairs, names, ips = [], set(), set()
    for i, entry in enumerate(devices):
        name = _site_text(entry, 'name', f"turnstiles[{i}]")
        ip = _site_text(entry, 'ip', f"turnstiles[{i}]")
        if name.lower() in names or ip in ips:
            raise SiteConfigError(f"turnstiles[{i}]: duplicate name or ip ({name}, {ip})")
        names.add(name.lower())
        ips.add(ip)
        pairs.append((name, ip))

    servers = []
    for i, entry in enumerate(data.get('servers', DEFAULT_SERVERS)):
        url = _site_text(entry, 'url', f"servers[{i}]")
        if urlparse(url).scheme not in ('http', 'https'):
            raise SiteConfigError(f"servers[{i}]: url must be http or https")
        servers.append({
            'name': _site_text(entry, 'name', f"servers[{i}]"),
            'ip': _site_text(entry, 'ip', f"servers[{i}]"),
            'url': url,
            'api_key': entry.get('api_key') is True,
        })
    return pairs, servers


def load_site_config(path):
    if not path:
        return list(DEFAULT_TURNSTILES), [dict(s) for s in DEFAULT_SERVERS]
    try:
        with open(path) as f:
            return parse_site_config(json.load(f))
    except (OSError, ValueError) as e:
        sys.exit(f"FATAL: cannot use DASHBOARD_SITE_FILE={path}: {e}")


_site_turnstiles, INFRASTRUCTURE_SERVERS = load_site_config(os.environ.get('DASHBOARD_SITE_FILE', '').strip())

turnstiles = [
    {'id': i, 'name': name, 'ip': ip, 'status': 'locked', 'pistol': 'Off', 'codes': 0}
    for i, (name, ip) in enumerate(_site_turnstiles, start=1)
]

def find_turnstile(device_name):
    """Return the configured turnstile for a device name (case-insensitive), or None.
    Every device-facing handler goes through this, so unknown names never create state."""
    if not isinstance(device_name, str):
        return None
    wanted = device_name.strip().lower()
    for ts in turnstiles:
        if ts['name'].lower() == wanted:
            return ts
    return None


def find_turnstile_by_ip(ip):
    for ts in turnstiles:
        if ts['ip'] == ip:
            return ts
    return None


# Device health tracking - stores health data from devices
device_health = {}  # device_name -> health_data with last_seen

# Pending commands queue - stores commands waiting for device pickup (HTTP fallback)
pending_commands = {}  # device_name -> {'command': 'reboot', 'issued_at': ...}

# Socket.IO device connection tracking
connected_devices = {}  # device_name -> {'sid': sid, 'connected_at': iso_timestamp, 'ip': ip}

# Timeout for considering a device offline (seconds) - used as HTTP fallback
DEVICE_TIMEOUT_SECONDS = 30

# A queued command that no device picked up is dropped after this long, so a reboot requested
# for an offline turnstile does not fire hours later in the middle of an event.
COMMAND_TTL_SECONDS = 120

def is_device_online(device_name):
    """Check if device is connected via Socket.IO or has recent HTTP health"""
    # Primary: check Socket.IO connection
    if device_name in connected_devices:
        return True
    # Fallback: check HTTP health timeout (for devices not yet migrated)
    health = device_health.get(device_name)
    if not health or 'last_seen' not in health:
        return False
    try:
        last_seen = datetime.fromisoformat(health['last_seen'])
        return (datetime.now() - last_seen).total_seconds() < DEVICE_TIMEOUT_SECONDS
    except:
        return False

# ============================================
# Infrastructure Server Health Monitoring
# ============================================

# INFRASTRUCTURE_SERVERS comes from the site layout above.
server_health = {}
ticketek_sync = {}
SERVER_CHECK_INTERVAL = 20
SERVER_CHECK_TIMEOUT = 4

def check_server_health(server):
    try:
        start = time.time()
        # Only the C# API servers get the API key: it unlocks their system metrics and Ticketek sync state.
        headers = api_headers() if server.get('api_key') else {}
        r = requests.get(server['url'], headers=headers, timeout=SERVER_CHECK_TIMEOUT)
        elapsed = int((time.time() - start) * 1000)
        http_ok = 200 <= r.status_code < 400
        online = http_ok
        metrics = {}
        tk_info = None
        try:
            data = r.json()
            result_obj = data.get('result') if isinstance(data, dict) else None
            if isinstance(result_obj, dict):
                if result_obj.get('status') == 'degraded':
                    online = False
                db_info = result_obj.get('database')
                if isinstance(db_info, dict) and db_info.get('connected') is False:
                    online = False
                if isinstance(result_obj.get('ticketek'), dict):
                    tk_info = result_obj['ticketek']
            elif isinstance(data, dict) and data.get('status') == 'degraded':
                online = False
            sys_info = (data.get('system') if isinstance(data, dict) else None) or (
                result_obj.get('system') if isinstance(result_obj, dict) else None
            )
            if isinstance(sys_info, dict):
                metrics = {
                    'cpuPercent': sys_info.get('cpuPercent', 0),
                    'memoryPercent': sys_info.get('memoryPercent', 0),
                    'diskPercent': sys_info.get('diskPercent', 0),
                }
        except Exception:
            pass
        entry = {
            'name': server['name'],
            'ip': server['ip'],
            'online': online,
            'status_code': r.status_code,
            'response_time_ms': elapsed,
            'last_checked': datetime.now().isoformat(),
            'metrics': metrics,
        }
        if tk_info is not None:
            entry['ticketek'] = tk_info
        return entry
    except Exception:
        return {
            'name': server['name'],
            'ip': server['ip'],
            'online': False,
            'status_code': 0,
            'response_time_ms': 0,
            'last_checked': datetime.now().isoformat(),
            'metrics': {},
        }

def server_health_monitor():
    global ticketek_sync
    while True:
        for server in INFRASTRUCTURE_SERVERS:
            result = check_server_health(server)
            prev = server_health.get(server['name'])
            if prev is not None:
                if prev['online'] and not result['online']:
                    notify_dispatcher.queue_event('server_offline', server['name'])
                elif not prev['online'] and result['online']:
                    notify_dispatcher.queue_event('server_online', server['name'])
            tk = result.get('ticketek')
            if isinstance(tk, dict):
                prev_err = ticketek_sync.get('lastError')
                new_err = tk.get('lastError')
                if new_err and new_err != prev_err:
                    notify_dispatcher.queue_event('ticketek_sync_error', f"{server['name']}: {new_err}")
                elif prev_err and not new_err and tk.get('lastSuccessUtc'):
                    notify_dispatcher.queue_event('ticketek_sync_recovered', server['name'])
                ticketek_sync = {
                    'enabled': bool(tk.get('enabled')),
                    'showName': tk.get('showName'),
                    'lastSuccessUtc': tk.get('lastSuccessUtc'),
                    'lastAttemptUtc': tk.get('lastAttemptUtc'),
                    'lastTicketCount': tk.get('lastTicketCount', 0),
                    'lastError': new_err,
                }
            server_health[server['name']] = result
        time.sleep(SERVER_CHECK_INTERVAL)


# ============================================
# Quentro Box Socket.IO Client
# ============================================

# 2026 season only. Empty (default since 2027, Ticketek season): no connection is attempted.
QUENTRO_BOX_URL = os.environ.get('QUENTRO_BOX_URL', '').strip()

quentro_stats = {}  # {issued, used, void, enabled, reissued, newcode, all, ...}

def get_quentro_show_id():
    """Fetch the current event's quentroEventId from the C# API"""
    try:
        resp = api_get("/Events/Current")
        data = resp.json()
        if data.get('success') and data.get('result'):
            show_id = data['result'].get('quentroEventId')
            if show_id:
                return str(show_id)
    except Exception as e:
        print(f"Failed to fetch quentroEventId: {e}")
    return None

def quentro_connection():
    """Connect to Quentro Box via raw WebSocket (Socket.IO v2 / Engine.IO v3 protocol).
    python-socketio v5 is incompatible with Socket.IO v2 servers, so we use websocket-client directly."""
    while True:
        show_id = get_quentro_show_id()
        if not show_id:
            print("Quentro: no quentroEventId found, retrying in 30s...")
            time.sleep(30)
            continue

        event_name = f'show-update-{show_id}'
        ws_url = QUENTRO_BOX_URL.replace('http://', 'ws://').replace('https://', 'wss://')
        ws_url += '/socket.io/?EIO=3&transport=websocket'

        print(f"Quentro: connecting to {QUENTRO_BOX_URL} for showId={show_id}")

        def on_message(ws, message):
            if message.startswith('0'):
                # Engine.IO open packet - send Socket.IO connect to namespace /
                ws.send('40')
            elif message == '40':
                # Socket.IO connected - send update-request event
                req = json.dumps({"showId": show_id})
                ws.send(f'42["update-request",{req}]')
                print(f"Quentro: connected, listening for {event_name}")
            elif message == '2':
                # Engine.IO ping - respond with pong
                ws.send('3')
            elif message.startswith('42'):
                try:
                    payload = json.loads(message[2:])
                    if len(payload) >= 2 and payload[0] == event_name:
                        quentro_stats.update(payload[1])
                except Exception:
                    pass

        def on_error(ws, error):
            print(f"Quentro: websocket error: {error}")

        def on_close(ws, *args):
            print("Quentro: disconnected")

        try:
            ws = ws_client.WebSocketApp(
                ws_url,
                on_message=on_message,
                on_error=on_error,
                on_close=on_close
            )
            ws.run_forever(ping_interval=0)  # Socket.IO v2 handles its own ping/pong
        except Exception as e:
            print(f"Quentro: connection failed: {e}")
        time.sleep(10)



def start_background_tasks():
    """Started from __main__ only, so importing this module (tests, tooling) has no side effects."""
    threading.Thread(target=server_health_monitor, daemon=True, name="ServerHealth").start()
    if QUENTRO_BOX_URL:
        threading.Thread(target=quentro_connection, daemon=True, name="QuentroBox").start()

# ============================================
# Authentication
# ============================================

def _wants_json():
    return request.path.startswith(('/api/', '/webauthn/', '/dashboard-data', '/fps'))


def login_required(f):
    """Operator session (browser)."""
    @wraps(f)
    def decorated_function(*args, **kwargs):
        if not session.get('user'):
            if _wants_json():
                return jsonify({'error': 'Login required'}), 401
            return redirect(url_for('login_page'))
        return f(*args, **kwargs)
    return decorated_function


def _key_matches(provided, expected):
    return isinstance(provided, str) and hmac.compare_digest(provided.encode(), expected.encode())


def device_key_required(f):
    """Turnstile firmware: shared device key in X-Device-Key."""
    @wraps(f)
    def decorated_function(*args, **kwargs):
        if not _key_matches(request.headers.get('X-Device-Key', ''), DEVICE_API_KEY):
            return jsonify({'error': 'Device key required'}), 401
        return f(*args, **kwargs)
    return decorated_function


def event_key_required(f):
    """C# API posting ticket events: key in X-Event-Key."""
    @wraps(f)
    def decorated_function(*args, **kwargs):
        if not _key_matches(request.headers.get('X-Event-Key', ''), API_EVENT_KEY):
            return jsonify({'error': 'Event key required'}), 401
        return f(*args, **kwargs)
    return decorated_function


def current_username():
    user = session.get('user') or {}
    return user.get('userName') or user.get('UserName') or ''


def current_roles():
    user = session.get('user') or {}
    return {str(r).lower() for r in (user.get('roles') or user.get('Roles') or [])}


@app.before_request
def reject_cross_site_writes():
    """CSRF guard for cookie-authenticated requests: a state-changing request that a browser
    sends from another site carries that site in Origin (or Referer) and is refused.
    Devices and the API authenticate with a key header and send neither."""
    if request.method in ('GET', 'HEAD', 'OPTIONS'):
        return None
    source = request.headers.get('Origin') or request.headers.get('Referer')
    if not source:
        return None
    if urlparse(source).netloc.lower() != request.host.lower():
        return jsonify({'error': 'Cross-site request refused'}), 403
    return None


# Login attempts per client address (the C# API also locks an account after repeated failures).
LOGIN_MAX_ATTEMPTS = 10
LOGIN_WINDOW_SECONDS = 60
_login_attempts = {}  # ip -> [timestamps]
_login_lock = threading.Lock()


def login_rate_limited(ip):
    now = time.time()
    with _login_lock:
        recent = [t for t in _login_attempts.get(ip, []) if now - t < LOGIN_WINDOW_SECONDS]
        limited = len(recent) >= LOGIN_MAX_ATTEMPTS
        if not limited:
            recent.append(now)
        _login_attempts[ip] = recent
        if len(_login_attempts) > 5000:  # bound memory under a distributed flood
            for key in [k for k, v in _login_attempts.items() if not v or now - v[-1] > LOGIN_WINDOW_SECONDS]:
                del _login_attempts[key]
        return limited


def start_session(user):
    session.clear()
    session.permanent = True
    session['user'] = user


# C# API Helper Functions
def fetch_ticket(ticket_code):
    """POST /Ticket/Verify (read-only check)"""
    try:
        resp = api_post("/Ticket/Verify", params={'code': ticket_code})
        data = resp.json()
        return data.get('result') if data.get('success') else None
    except Exception:
        return None


_api_cache = {}
_api_cache_lock = threading.Lock()
EVENT_CACHE_TTL = 30.0
STATS_CACHE_TTL = 2.0


def _cached_fetch(key, ttl, loader):
    now = time.monotonic()
    with _api_cache_lock:
        entry = _api_cache.get(key)
        if entry is not None and now < entry[0]:
            return entry[1]
    val = loader()
    if val is not None:
        with _api_cache_lock:
            _api_cache[key] = (time.monotonic() + ttl, val)
    return val


def fetch_current_event():
    """GET /Events/Current (cached briefly to avoid hammering the API across open tabs)"""
    def _load():
        try:
            data = api_get("/Events/Current").json()
            return data.get('result') if data.get('success') else None
        except Exception:
            return None
    return _cached_fetch('current_event', EVENT_CACHE_TTL, _load)

def fetch_event_stats():
    """GET /Events/Stats (cached briefly to avoid hammering SQL Server across open tabs)"""
    def _load():
        try:
            data = api_get("/Events/Stats").json()
            return data.get('result') if data.get('success') else None
        except Exception:
            return None
    return _cached_fetch('event_stats', STATS_CACHE_TTL, _load)

def fetch_gates():
    """GET /Gates/Gates"""
    try:
        data = api_get("/Gates/Gates").json()
        return data.get('result', []) if data.get('success') else []
    except Exception:
        return []

def fetch_devices():
    """GET /Gates/Devices"""
    try:
        data = api_get("/Gates/Devices").json()
        return data.get('result', []) if data.get('success') else []
    except Exception:
        return []

def fetch_authorized_user(username):
    """GET /Auth/User - the account as it is right now, or None if it may not log in any more."""
    try:
        data = api_get("/Auth/User", params={'username': username}).json()
        return data.get('result') if data.get('success') else None
    except Exception:
        return None

# ============================================
# Login / Logout Routes
# ============================================

@app.route('/login', methods=['GET'])
def login_page():
    if session.get('user'):
        return redirect(url_for('home'))
    return render_template('login.html', passkeys_enabled=PASSKEYS_ENABLED)

@app.route('/login', methods=['POST'])
def login_submit():
    def failed(message, status):
        return render_template('login.html', error=message, passkeys_enabled=PASSKEYS_ENABLED), status

    if login_rate_limited(request.remote_addr or 'unknown'):
        return failed('Demasiados intentos. Espere un minuto.', 429)

    username = request.form.get('username', '')
    password = request.form.get('password', '')

    try:
        resp = api_post("/Auth", json={'username': username, 'password': password})
        data = resp.json()
    except requests.exceptions.ConnectionError:
        return failed('Cannot connect to API server', 503)
    except Exception:
        return failed('Login failed', 502)

    if resp.ok and data.get('success') and data.get('result', {}).get('user'):
        # Only the user record is kept. The API token is not stored: the session cookie is
        # signed but readable, and this server talks to the API with its own key.
        start_session(data['result']['user'])
        audit.info("login user=%s ip=%s method=password", current_username(), request.remote_addr)
        return redirect(url_for('home'))

    audit.info("login_failed user=%s ip=%s", username[:64], request.remote_addr)
    return failed('Invalid credentials', 401)

@app.route('/logout')
def logout():
    session.clear()
    return redirect(url_for('login_page'))

# ============================================
# WebAuthn / Passkey Routes
# ============================================

def _b64url(data):
    return base64.urlsafe_b64encode(data).decode().rstrip('=')

def _b64url_decode(text):
    return base64.urlsafe_b64decode(text + '=' * (-len(text) % 4))

_webauthn_challenges = {}
_webauthn_challenges_lock = threading.Lock()
WEBAUTHN_CHALLENGE_TTL = 120.0


def _store_webauthn_challenge(challenge_bytes):
    now = time.monotonic()
    nonce = _b64url(os.urandom(16))
    with _webauthn_challenges_lock:
        expired = [k for k, (exp, _) in _webauthn_challenges.items() if now >= exp]
        for k in expired:
            del _webauthn_challenges[k]
        _webauthn_challenges[nonce] = (now + WEBAUTHN_CHALLENGE_TTL, challenge_bytes)
    session['webauthn_challenge_id'] = nonce


def _pop_webauthn_challenge():
    nonce = session.pop('webauthn_challenge_id', None)
    if not nonce:
        raise ValueError("Missing WebAuthn challenge")
    with _webauthn_challenges_lock:
        entry = _webauthn_challenges.pop(nonce, None)
    if not entry or time.monotonic() >= entry[0]:
        raise ValueError("Expired or invalid WebAuthn challenge")
    return entry[1]


def passkeys_required(f):
    @wraps(f)
    def decorated_function(*args, **kwargs):
        if not PASSKEYS_ENABLED:
            return jsonify({'success': False,
                            'error': 'Passkeys are not configured on this server'}), 501
        return f(*args, **kwargs)
    return decorated_function

@app.route('/webauthn/register/options', methods=['POST'])
@login_required
@passkeys_required
def webauthn_register_options():
    username = current_username()
    existing = webauthn_store.get_credentials_for_user(username)

    # Reuse user_id if user already has credentials, otherwise generate new
    if existing:
        user_id = _b64url_decode(existing[0]['user_id'])
    else:
        user_id = os.urandom(32)

    exclude = [
        PublicKeyCredentialDescriptor(id=_b64url_decode(c['credential_id']))
        for c in existing
    ]

    options = generate_registration_options(
        rp_id=WEBAUTHN_RP_ID,
        rp_name=WEBAUTHN_RP_NAME,
        user_id=user_id,
        user_name=username,
        user_display_name=(session['user'].get('name') or username),
        exclude_credentials=exclude,
        # Discoverable credential: login does not need a list of credential ids from the server.
        authenticator_selection=AuthenticatorSelectionCriteria(
            resident_key=ResidentKeyRequirement.REQUIRED,
            user_verification=UserVerificationRequirement.REQUIRED,
        ),
    )

    _store_webauthn_challenge(options.challenge)
    session['webauthn_user_id'] = _b64url(user_id)

    return app.response_class(
        response=options_to_json(options),
        content_type='application/json',
    )

@app.route('/webauthn/register/verify', methods=['POST'])
@login_required
@passkeys_required
def webauthn_register_verify():
    try:
        challenge = _pop_webauthn_challenge()
        user_id_b64 = session.pop('webauthn_user_id')

        verification = verify_registration_response(
            credential=request.get_json(),
            expected_challenge=challenge,
            expected_rp_id=WEBAUTHN_RP_ID,
            expected_origin=WEBAUTHN_ORIGIN,
            require_user_verification=True,
        )

        webauthn_store.save_credential(
            credential_id=_b64url(verification.credential_id),
            public_key=_b64url(verification.credential_public_key),
            sign_count=verification.sign_count,
            user_id=user_id_b64,
            username=current_username(),
        )
        audit.info("passkey_registered user=%s ip=%s", current_username(), request.remote_addr)
        return jsonify({'success': True})
    except Exception as e:
        log.warning("Passkey registration failed: %s", e)
        return jsonify({'success': False, 'error': 'Registration failed'}), 400

@app.route('/webauthn/login/options', methods=['POST'])
@passkeys_required
def webauthn_login_options():
    # No allow list: the authenticator offers its own (discoverable) credentials, so anonymous
    # callers learn nothing about which credentials exist.
    options = generate_authentication_options(
        rp_id=WEBAUTHN_RP_ID,
        user_verification=UserVerificationRequirement.REQUIRED,
    )

    _store_webauthn_challenge(options.challenge)

    return app.response_class(
        response=options_to_json(options),
        content_type='application/json',
    )

@app.route('/webauthn/login/verify', methods=['POST'])
@passkeys_required
def webauthn_login_verify():
    rejected = (jsonify({'success': False, 'error': 'Authentication failed'}), 400)
    if login_rate_limited(request.remote_addr or 'unknown'):
        return jsonify({'success': False, 'error': 'Too many attempts'}), 429
    try:
        challenge = _pop_webauthn_challenge()
        body = request.get_json()

        # Find credential by raw ID
        raw_id_b64 = body.get('rawId', body.get('id', ''))
        stored = webauthn_store.get_credential_by_id(raw_id_b64)
        if not stored:
            return rejected

        verification = verify_authentication_response(
            credential=body,
            expected_challenge=challenge,
            expected_rp_id=WEBAUTHN_RP_ID,
            expected_origin=WEBAUTHN_ORIGIN,
            credential_public_key=_b64url_decode(stored['public_key']),
            credential_current_sign_count=stored['sign_count'],
            require_user_verification=True,
        )

        webauthn_store.update_sign_count(raw_id_b64, verification.new_sign_count)
    except Exception as e:
        log.warning("Passkey login failed: %s", e)
        return rejected

    # The passkey proves who is there; the API decides whether that account may still log in
    # (deleted, locked or role removed since the passkey was registered).
    user = fetch_authorized_user(stored['username'])
    if not user:
        audit.info("login_failed user=%s ip=%s method=passkey reason=not_authorized",
                   stored['username'], request.remote_addr)
        return rejected

    start_session(user)
    audit.info("login user=%s ip=%s method=passkey", current_username(), request.remote_addr)
    return jsonify({'success': True, 'redirect': url_for('home')})

# ============================================
# Server Health Endpoint
# ============================================

@app.route('/health/live')
def health_live():
    """Process-only liveness probe: never calls external dependencies."""
    return jsonify({'status': 'alive'})

@app.route('/health')
def health():
    """Public liveness check. System metrics only for a logged-in operator or a caller with a key."""
    api_ok = False
    try:
        r = api_get("/api/health", timeout=3)
        api_ok = r.status_code == 200
    except Exception:
        pass

    report = {
        'status': 'healthy' if api_ok else 'degraded',
        'timestamp': datetime.now().isoformat(),
    }
    trusted = (session.get('user')
               or _key_matches(request.headers.get('X-Device-Key', ''), DEVICE_API_KEY)
               or _key_matches(request.headers.get('X-Event-Key', ''), API_EVENT_KEY))
    if not trusted:
        return jsonify(report)

    cpu = psutil.cpu_percent(interval=0.1)
    mem = psutil.virtual_memory()
    disk = psutil.disk_usage('/')
    report.update({
        'uptimeSeconds': int((datetime.now() - APP_START_TIME).total_seconds()),
        'system': {
            'cpuPercent': cpu,
            'memoryPercent': mem.percent,
            'memoryUsedMb': mem.used // (1024 * 1024),
            'memoryTotalMb': mem.total // (1024 * 1024),
            'diskPercent': disk.percent,
            'diskFreeMb': disk.free // (1024 * 1024),
        },
        'dependencies': {
            'carnavalApi': api_ok
        }
    })
    return jsonify(report)

# ============================================
# Protected Dashboard Routes
# ============================================

@app.route('/')
@login_required
def home():
    # Pass a variable to the HTML template
    return render_template('index.html', title='TURNSTILE MONITOR', data=turnstiles,
                           passkeys_enabled=PASSKEYS_ENABLED)

@app.route('/fps')
@login_required
def fps():
    # Pass a variable to the HTML template
    return turnstiles

@app.route('/dashboard-data')
@login_required
def dashboard_data():
    # Fetch from C# API
    event = fetch_current_event()
    stats = fetch_event_stats()

    # Build device-to-peopleCount map from stats, keyed by IP (NroSerie)
    device_counts = {}
    if stats and stats.get('gates'):
        for gate in stats['gates']:
            for device in gate.get('accessDevices', []):
                device_counts[device['deviceName']] = {
                    'peopleCount': device['peopleCount'],
                    'gateName': gate['gateName'],
                    'gateNickName': device.get('gateNickName', ''),
                    'friendlyName': device.get('friendlyName')
                }

    # Merge with local turnstile state and health info
    merged = []
    for ts in turnstiles:
        # Match by IP (deviceName = NroSerie from DB)
        api_data = device_counts.get(ts['ip'], {})
        # Health is stored under the configured device name
        health = device_health.get(ts['name']) or {}
        online = is_device_online(ts['name'])

        merged.append({
            'id': ts['id'],
            'name': ts['name'],
            'friendlyName': api_data.get('friendlyName') or ts['name'],
            'status': ts['status'],
            'pistol': ts['pistol'],
            'codes': api_data.get('peopleCount', 0),
            'gate': api_data.get('gateName', ''),
            'gateNickName': api_data.get('gateNickName', ''),
            'online': online,
            'health': {
                'scanner': health.get('scanner', {}).get('connected', False) if health else False,
                'scanner_disconnects': health.get('scanner', {}).get('disconnect_count', 0) if health else 0,
                'scanner_reconnects': health.get('scanner', {}).get('reconnect_count', 0) if health else 0,
                'display': health.get('display', {}).get('connected', False) if health else False,
                'network': health.get('network', {}).get('connected', False) if health else False,
                'cpu': health.get('system', {}).get('cpu_percent', 0) if health else 0,
                'memory': health.get('system', {}).get('memory_percent', 0) if health else 0,
                'temperature': health.get('system', {}).get('temperature') if health else None,
                'last_seen': health.get('last_seen') if health else None,
                'ip': health.get('ip') if health else None
            }
        })

    return {
        'event': event,
        'stats': {
            'totalTickets': stats.get('totalTickets', 0) if stats else 0,
            'usedTickets': stats.get('usedTickets', 0) if stats else 0,
            'remainingTickets': stats.get('remainingTickets', 0) if stats else 0,
            # Public sales read by code (Ticketek; Quentro in 2026). 'quentroUsed' kept for old pages.
            'externalUsed': stats.get('externalUsed', 0) if stats else 0,
            'quentroUsed': stats.get('externalUsed', 0) if stats else 0,
            'ticketekSold': stats.get('ticketekSold', 0) if stats else 0,
            'ticketekUsed': stats.get('ticketekUsed', 0) if stats else 0,
            'ticketekRemaining': stats.get('ticketekRemaining', 0) if stats else 0,
            'collaboratorUsed': stats.get('collaboratorUsed', 0) if stats else 0,
            'collaboratorRemaining': stats.get('collaboratorRemaining', 0) if stats else 0,
        },
        'quentro': {
            'issued': quentro_stats.get('issued', 0),
            'used': quentro_stats.get('used', 0),
            'void': quentro_stats.get('void', 0),
            'all': quentro_stats.get('all', 0),
            'connected': bool(quentro_stats),
        },
        'turnstiles': merged,
        'servers': list(server_health.values()),
        'ticketekSync': ticketek_sync,
        'apiOnline': stats is not None
    }

# ============================================
# Device API Routes (device key required)
# ============================================

def _device_from_request():
    """Resolve the turnstile a device request refers to: by name (current firmware) or by the
    'ip' parameter (legacy firmware). Returns None for anything not in the configured list."""
    device_name = request.args.get('device')
    if device_name:
        return find_turnstile(device_name)
    return find_turnstile_by_ip(request.args.get('ip', ''))


@app.route('/api/hello', methods=['GET'])
@device_key_required
def hello():
    ts = _device_from_request()
    return jsonify({"message": f"Hello, {ts['name'] if ts else 'unknown device'}!"})

@app.route('/api/pistol', methods=['GET'])
@device_key_required
def pistol():
    ts = _device_from_request()
    if not ts:
        return jsonify({"error": "Device not found"}), 404
    ts['pistol'] = 'On' if request.args.get('pistol', 'Off') == 'On' else 'Off'
    return jsonify({"message": f"Pistol {ts['pistol']} @ {ts['name']}"})

@app.route('/api/status', methods=['GET'])
@device_key_required
def status():
    ts = _device_from_request()
    if not ts:
        return jsonify({"error": "Device not found"}), 404
    ts['status'] = 'unlocked' if request.args.get('status', 'locked') == 'unlocked' else 'locked'
    return jsonify({"message": f"Status {ts['status']} @ {ts['name']}"})

@app.route('/api/code', methods=['GET'])
@device_key_required
def code():
    ts = _device_from_request()
    if not ts:
        return jsonify({"error": "Device not found"}), 404
    ts['codes'] += 1
    return jsonify({"message": f"New Code @ {ts['name']}"})

# ============================================
# Ticket lookup (operator)
# ============================================

@app.route('/api/ticket', methods=['POST'])
@login_required
def ticket():
    data = request.get_json(silent=True)
    if not data:
        return jsonify({'error': 'No data provided'}), 400

    ticket_code = data.get('ticket')
    if not isinstance(ticket_code, str) or not ticket_code.strip() or len(ticket_code) > 128:
        return jsonify({'error': 'Ticket code required', 'status': 'error'}), 400

    result = fetch_ticket(ticket_code.strip())

    if result:
        ticket_status = result.get('ticketStatus', {})
        status_name = ticket_status.get('name', '')
        is_valid = result.get('isValid', False)
        status_key = 'success' if is_valid else ('already_used' if status_name.lower() == 'used' else status_name.lower())
        source = result.get('source') or ''
        gate = result.get('gate')

        return jsonify({
            'status': status_key,
            'message': f'{result.get("m1", "")} - {result.get("m2", "")}',
            'deviceName': gate or source or 'Ticket',
            'usedDate': result.get('usedDate'),
            'gate': gate,
            'source': source,
            'ticketStatus': status_name,
            'data': result
        })
    else:
        return jsonify({
            'status': 'error',
            'message': 'Failed to validate ticket',
            'deviceName': 'System'
        })

# ============================================
# Ticket Event Notification Endpoint (C# API, event key required)
# ============================================

TICKET_EVENT_STATUSES = {'success', 'already_used', 'invalid', 'wrong_event'}

def _text(value, limit):
    """Event fields end up in operator browsers: keep them short plain strings."""
    return str(value)[:limit] if value is not None else ''

@app.route('/api/ticket-event', methods=['POST'])
@event_key_required
def ticket_event():
    """Receive ticket validation event from C# API and broadcast to clients"""
    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify({'error': 'No data provided'}), 400

    status_value = data.get('status')
    if status_value not in TICKET_EVENT_STATUSES:
        status_value = 'invalid'

    # The API identifies the device by its address; show the configured name instead.
    device = _text(data.get('device'), 64)
    ts = find_turnstile_by_ip(device)

    # Broadcast to all connected Socket.IO clients
    socketio.emit('ticket_validated', {
        'code': _text(data.get('code'), 128),
        'device': device,
        'deviceName': ts['name'] if ts else _text(data.get('deviceName'), 64),
        'gateName': _text(data.get('gateName'), 64),
        'status': status_value,
        'message': _text(data.get('message'), 64),
        'timestamp': _text(data.get('timestamp'), 40) or datetime.now().isoformat()
    })

    return jsonify({'success': True})

# ============================================
# Device Health Monitoring Endpoints
# ============================================

HEALTH_SECTIONS = ('network', 'scanner', 'display', 'system')

def store_device_health(data):
    """Validate and store a health report (HTTP and Socket.IO share this).
    Returns the turnstile, or None when the report is not from a configured device."""
    if not isinstance(data, dict):
        return None
    ts = find_turnstile(data.get('device'))
    if not ts:
        return None
    name = ts['name']

    # Keep only the known sections, and only if they are objects: the dashboard reads
    # report['scanner']['connected'] and friends on every poll.
    report = {'device': name, 'ip': _text(data.get('ip'), 64)}
    for section in HEALTH_SECTIONS:
        value = data.get(section)
        report[section] = value if isinstance(value, dict) else {}
    if isinstance(data.get('uptime_seconds'), (int, float)):
        report['uptime_seconds'] = data['uptime_seconds']

    prev = device_health.get(name)
    prev_scanner = prev.get('scanner', {}).get('connected', False) if prev else None
    new_scanner = bool(report['scanner'].get('connected', False))
    if prev_scanner is not None and prev_scanner != new_scanner:
        notify_dispatcher.queue_event('scanner_reconnected' if new_scanner else 'scanner_disconnected', name)

    report['last_seen'] = datetime.now().isoformat()
    device_health[name] = report
    ts['online'] = True
    ts['pistol'] = 'On' if new_scanner else 'Off'
    return ts

@app.route('/api/health', methods=['POST'])
@device_key_required
def report_health():
    """Receive health report from device"""
    if not store_device_health(request.get_json(silent=True)):
        return jsonify({'error': 'Unknown device'}), 404
    return jsonify({'success': True})

@app.route('/api/health/<device_name>', methods=['GET'])
@login_required
def get_health(device_name):
    """Get health data for a specific device"""
    ts = find_turnstile(device_name)
    health = device_health.get(ts['name']) if ts else None
    if not health:
        return jsonify({'error': 'Device not found'}), 404
    return jsonify({
        **health,
        'online': is_device_online(ts['name'])
    })

@app.route('/api/health', methods=['GET'])
@login_required
def get_all_health():
    """Get health data for all devices"""
    result = {}
    for name, health in device_health.items():
        result[name] = {
            **health,
            'online': is_device_online(name)
        }
    return jsonify(result)

# ============================================
# Remote Command Endpoints
# ============================================

VALID_COMMANDS = ['reboot', 'shutdown', 'restart_service', 'lcd_init']

@app.route('/api/commands/<device_name>', methods=['GET'])
@device_key_required
def get_command(device_name):
    """Device polls for pending commands - returns and clears pending command"""
    ts = find_turnstile(device_name)
    cmd_data = pending_commands.pop(ts['name'], None) if ts else None
    if cmd_data:
        age = (datetime.now() - datetime.fromisoformat(cmd_data['issued_at'])).total_seconds()
        if age <= COMMAND_TTL_SECONDS:
            audit.info("command_picked_up device=%s command=%s age=%ds", ts['name'], cmd_data['command'], age)
            return jsonify({'command': cmd_data['command']})
        audit.info("command_expired device=%s command=%s age=%ds", ts['name'], cmd_data['command'], age)
    return jsonify({'command': None})

@app.route('/api/commands/<device_name>', methods=['POST'])
@login_required
def issue_command(device_name):
    """An operator issues a command to a device"""
    if COMMAND_ROLES and not (COMMAND_ROLES & current_roles()):
        audit.info("command_denied user=%s ip=%s device=%s", current_username(), request.remote_addr, device_name[:64])
        return jsonify({'error': 'Your role may not send commands'}), 403

    data = request.get_json(silent=True)
    if not isinstance(data, dict):
        return jsonify({'error': 'No data provided'}), 400

    command = data.get('command')
    if command not in VALID_COMMANDS:
        return jsonify({'error': f'Invalid command. Valid commands: {VALID_COMMANDS}'}), 400

    ts = find_turnstile(device_name)
    if not ts:
        return jsonify({'error': 'Unknown device'}), 404
    name = ts['name']

    # Try Socket.IO push first, fall back to HTTP polling queue
    delivered = name in connected_devices
    if delivered:
        socketio.emit('command', {'command': command}, namespace='/devices', to=name)
    else:
        pending_commands[name] = {
            'command': command,
            'issued_at': datetime.now().isoformat()
        }

    audit.info("command user=%s ip=%s device=%s command=%s delivered=%s",
               current_username(), request.remote_addr, name, command, delivered)
    return jsonify({
        'success': True,
        'message': f"{command} {'sent to' if delivered else 'queued for'} {name}",
        'delivered': delivered
    })

@app.route('/api/commands', methods=['GET'])
@login_required
def get_pending_commands():
    """Get all pending commands (operator view)"""
    return jsonify(pending_commands)

# ============================================
# Web Push Subscription Endpoints
# ============================================

@app.route('/sw.js')
def service_worker():
    """Serve service worker from root so its scope covers the whole site"""
    return app.send_static_file('sw.js'), 200, {'Content-Type': 'application/javascript'}

@app.route('/api/push/vapid-public-key', methods=['GET'])
def push_vapid_key():
    """Return VAPID public key for client-side push subscription"""
    return jsonify({'publicKey': _vapid_public})

def _is_public_https_push_endpoint(endpoint):
    if not isinstance(endpoint, str) or len(endpoint) > 2048:
        return False
    parsed = urlparse(endpoint)
    if parsed.scheme != 'https' or not parsed.hostname:
        return False
    host = parsed.hostname.lower().rstrip('.')
    if host in ('localhost', 'localhost.localdomain') or host.endswith('.local') or host.endswith('.svc') or host.endswith('.internal'):
        return False
    try:
        ip = ipaddress.ip_address(host)
        if not ip.is_global:
            return False
    except ValueError:
        if '.' not in host:
            return False
    return True


@app.route('/api/push/subscribe', methods=['POST'])
@login_required
def push_subscribe():
    """Store a push subscription"""
    if not webpush_channel:
        return jsonify({'error': 'Web Push not configured'}), 501
    sub = request.get_json(silent=True)
    endpoint = sub.get('endpoint') if isinstance(sub, dict) else None
    keys = sub.get('keys') if isinstance(sub, dict) else None
    # The server will POST to this URL: only accept public https push services with valid keys.
    if (not _is_public_https_push_endpoint(endpoint)
            or not isinstance(keys, dict)
            or not isinstance(keys.get('p256dh'), str) or not keys.get('p256dh').strip()
            or not isinstance(keys.get('auth'), str) or not keys.get('auth').strip()):
        return jsonify({'error': 'Invalid subscription'}), 400
    webpush_channel.add_subscription(sub)
    return jsonify({'success': True})

@app.route('/api/push/unsubscribe', methods=['POST'])
@login_required
def push_unsubscribe():
    """Remove a push subscription"""
    if not webpush_channel:
        return jsonify({'error': 'Web Push not configured'}), 501
    data = request.get_json(silent=True)
    endpoint = data.get('endpoint') if isinstance(data, dict) else None
    if not endpoint:
        return jsonify({'error': 'Endpoint required'}), 400
    webpush_channel.remove_subscription(endpoint)
    return jsonify({'success': True})

# ============================================
# Socket.IO: browsers (default namespace, operator session required)
# ============================================

@socketio.on('connect')
def browser_connected():
    """Live events carry ticket codes and device state: only logged-in operators may listen."""
    if not session.get('user'):
        return False

# ============================================
# Socket.IO Device Namespace (/devices, device key required)
# ============================================

def _device_for_sid(sid):
    for name, info in connected_devices.items():
        if info['sid'] == sid:
            return find_turnstile(name)
    return None

@socketio.on('connect', namespace='/devices')
def device_connected(auth=None):
    """Device connected - must present the device key, then send 'register' with its name"""
    key = auth.get('key') if isinstance(auth, dict) else None
    if not _key_matches(key or request.headers.get('X-Device-Key', ''), DEVICE_API_KEY):
        log.warning("Device socket refused (bad key) from %s", request.remote_addr)
        return False

@socketio.on('register', namespace='/devices')
def device_register(data):
    """Device registers itself after connecting"""
    ts = find_turnstile(data.get('device') if isinstance(data, dict) else None)
    if not ts:
        return
    name = ts['name']
    ip = _text(data.get('ip', 'unknown'), 64)

    # Clean up any previous registration on the same socket so disconnect cannot leave stale state.
    for old_name, info in list(connected_devices.items()):
        if info['sid'] == request.sid and old_name != name:
            del connected_devices[old_name]
            leave_room(old_name, namespace='/devices')

    connected_devices[name] = {
        'sid': request.sid,
        'connected_at': datetime.now().isoformat(),
        'ip': ip
    }
    join_room(name, namespace='/devices')
    ts['online'] = True

    log.info("Device registered: %s (sid=%s, ip=%s)", name, request.sid, ip)
    # Notify browser clients
    socketio.emit('device_online', {'device': name, 'ip': ip})
    notify_dispatcher.queue_event('device_online', name)

@socketio.on('disconnect', namespace='/devices')
def device_disconnected(*args):
    """Device disconnected - find by sid and mark offline"""
    sid = request.sid
    device_name = None
    for name, info in list(connected_devices.items()):
        if info['sid'] == sid:
            device_name = name
            del connected_devices[name]
            break

    if device_name:
        log.info("Device disconnected: %s", device_name)
        # Notify browser clients
        socketio.emit('device_offline', {'device': device_name})
        notify_dispatcher.queue_event('device_offline', device_name)

@socketio.on('health', namespace='/devices')
def device_health_event(data):
    """Receive health report via Socket.IO (bound to the device this socket registered as)."""
    ts = _device_for_sid(request.sid)
    if not ts or not isinstance(data, dict):
        return
    bound = dict(data)
    bound['device'] = ts['name']
    store_device_health(bound)

@socketio.on('status_change', namespace='/devices')
def device_status_change(data):
    """Device reports status change (locked/unlocked)"""
    # A socket speaks for the device it registered as, not for whatever name it sends.
    ts = _device_for_sid(request.sid)
    if not ts or not isinstance(data, dict):
        return
    ts['status'] = 'unlocked' if data.get('status') == 'unlocked' else 'locked'
    # Notify browser clients for toast
    socketio.emit('turnstile_status', {'device': ts['name'], 'status': ts['status']})

@socketio.on('pistol_change', namespace='/devices')
def device_pistol_change(data):
    """Device reports pistol (scanner) change"""
    ts = _device_for_sid(request.sid)
    if not ts or not isinstance(data, dict):
        return
    ts['pistol'] = 'On' if data.get('pistol') == 'On' else 'Off'

@socketio.on('code_scanned', namespace='/devices')
def device_code_scanned(data):
    """Device reports a code was scanned"""
    ts = _device_for_sid(request.sid)
    if ts:
        ts['codes'] += 1

if __name__ == '__main__':
    start_background_tasks()
    # 127.0.0.1 behind a host nginx; the container image sets DASHBOARD_BIND=0.0.0.0.
    socketio.run(app, host=os.environ.get('DASHBOARD_BIND', '127.0.0.1'),
                 port=int(os.environ.get('DASHBOARD_PORT', '5000')), debug=False)
