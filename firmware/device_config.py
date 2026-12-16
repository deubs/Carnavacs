"""Turnstile settings, read once at import.

Values come from environment variables, normally loaded by systemd from /etc/molinete.env
(see device.env.example). Nothing secret lives in this repository.
"""
import os
import sys

ENV_FILE = os.environ.get('MOLINETE_ENV_FILE', '/etc/molinete.env')


def _load_env_file(path):
    """Minimal KEY=VALUE reader so the program also works when started by hand."""
    try:
        with open(path) as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith('#') or '=' not in line:
                    continue
                key, value = line.split('=', 1)
                os.environ.setdefault(key.strip(), value.strip().strip('"').strip("'"))
    except OSError:
        pass


_load_env_file(ENV_FILE)

def _env_str(name, default):
    val = os.environ.get(name, '').strip()
    return val if val else default


def _env_float(name, default):
    val = os.environ.get(name, '').strip()
    if not val:
        return default
    try:
        return float(val)
    except ValueError:
        return default


def _env_int(name, default):
    val = os.environ.get(name, '').strip()
    if not val:
        return default
    try:
        return int(val)
    except ValueError:
        return default


API_URL = _env_str('API_URL', 'http://192.168.40.100').rstrip('/')
API_VALIDATE_URL = f"{API_URL}/Ticket/Validate"
API_VERIFY_URL = f"{API_URL}/Ticket/Verify"
API_KEY = os.environ.get('API_KEY', '')
API_TIMEOUT_SECONDS = _env_float('API_TIMEOUT_SECONDS', 3.0)

DASHBOARD_URL = _env_str('DASHBOARD_URL', 'http://192.168.40.244').rstrip('/')
DASHBOARD_DEVICE_KEY = os.environ.get('DASHBOARD_DEVICE_KEY', '')

# Host used to decide whether the LAN is up (TCP port 80). Defaults to the API host.
LAN_CHECK_HOST = _env_str('LAN_CHECK_HOST', API_URL.split('://', 1)[-1].split('/')[0].split(':')[0])

# Longest time the arm stays released waiting for the person to pass. Then it locks again.
UNLOCK_TIMEOUT_SECONDS = _env_float('UNLOCK_TIMEOUT_SECONDS', 8.0)

if not API_KEY:
    print(f"WARNING: API_KEY is not set (expected in {ENV_FILE}); every validation will be refused",
          file=sys.stderr)

for _name, _value in (('API_KEY', API_KEY), ('DASHBOARD_DEVICE_KEY', DASHBOARD_DEVICE_KEY)):
    if any(c.isspace() for c in _value) or '#' in _value:
        # systemd keeps "# comment" after a value as part of it.
        print(f"WARNING: {_name} contains spaces or '#': put comments on their own line in {ENV_FILE}",
              file=sys.stderr)


def _lan_check_port(url):
    scheme, _, rest = url.partition('://')
    hostport = rest.split('/')[0]
    if ':' in hostport:
        try:
            return int(hostport.rsplit(':', 1)[1])
        except ValueError:
            pass
    return 443 if scheme.lower() == 'https' else 80


# TCP port probed by checklan: the API's own port.
LAN_CHECK_PORT = _env_int('LAN_CHECK_PORT', _lan_check_port(API_URL))



def idle_text(today=None):
    """First LCD line while idle: IDLE_TEXT, or "CARNAVAL <season year>". The carnival runs
    January to March, so from June on the next year is shown (December tests say 2027)."""
    custom = os.environ.get('IDLE_TEXT', '').strip()
    if custom:
        return custom
    import datetime
    today = today or datetime.date.today()
    return f"CARNAVAL {today.year + (1 if today.month >= 6 else 0)}"


def api_headers():
    return {'X-API-Key': API_KEY, 'Content-Type': 'application/json'}


def dashboard_headers():
    return {'X-Device-Key': DASHBOARD_DEVICE_KEY}
