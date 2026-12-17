"""Test setup: the dashboard reads its secrets at import time, so they are set here first."""
import os
import sys
import tempfile

DEVICE_KEY = 'test-device-key-' + 'd' * 32
EVENT_KEY = 'test-event-key-' + 'e' * 32

os.environ.update({
    'DASHBOARD_ASYNC_MODE': 'threading',
    'FLASK_SECRET_KEY': 'test-flask-secret-' + 'f' * 32,
    'CARNAVAL_API_KEY': 'test-api-key-' + 'a' * 32,
    'DEVICE_API_KEY': DEVICE_KEY,
    'API_EVENT_KEY': EVENT_KEY,
    'CARNAVAL_API_URL': 'http://api.invalid',
    'TRUSTED_PROXIES': '0',
    'WEBAUTHN_RP_ID': 'dashboard.test',
    'WEBAUTHN_ORIGIN': 'https://dashboard.test',
    'DASHBOARD_DATA_DIR': tempfile.mkdtemp(prefix='dashboard-test-'),
})
for name in ('TELEGRAM_BOT_TOKEN', 'SLACK_WEBHOOK_URL', 'VAPID_PRIVATE_KEY', 'DASHBOARD_COMMAND_ROLES'):
    os.environ.pop(name, None)

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'api_server'))
