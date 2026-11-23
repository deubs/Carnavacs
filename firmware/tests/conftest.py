"""Load the turnstile firmware on a normal PC: hardware modules are replaced by stubs."""
import os
import sys
import tempfile
import types
from unittest import mock

FIRMWARE = os.path.join(os.path.dirname(__file__), '..')
sys.path.insert(0, FIRMWARE)

os.environ.update({
    'MOLINETE_ENV_FILE': '/nonexistent',
    'API_URL': 'http://api.test',
    'API_KEY': 'device-key-for-tests',
    'DASHBOARD_URL': 'http://dash.test',
    'DASHBOARD_DEVICE_KEY': 'dash-key-for-tests',
    'LAN_CHECK_HOST': '127.0.0.1',
    'UNLOCK_TIMEOUT_SECONDS': '0.2',
})


def _stub(name, **attrs):
    module = types.ModuleType(name)
    module.__dict__.update(attrs)
    sys.modules[name] = module
    return module


class _Pin:
    state = 1


class _Device:
    def __init__(self, *args, **kwargs):
        self.pin = _Pin()

    def on(self):
        self.is_on = True

    def off(self):
        self.is_on = False


_stub('serial', Serial=mock.MagicMock(), EIGHTBITS=8, PARITY_NONE='N', STOPBITS_ONE=1)
_stub('LCDI2C', LCD=mock.MagicMock(), LCD_LINE_1=0x80, LCD_LINE_2=0xC0)
_stub('evdev', InputDevice=mock.MagicMock(), categorize=mock.MagicMock(),
      ecodes=types.SimpleNamespace(EV_KEY=1), list_devices=lambda: [])
_stub('gpiozero', Button=_Device, DigitalInputDevice=_Device, OutputDevice=_Device)
_stub('wiringpi')
try:
    import socketio  # noqa: F401  (real client when installed; the firmware only builds a Client)
except ImportError:
    _stub('socketio', Client=mock.MagicMock())

# The firmware writes logs under /home/pi on Raspberry builds; tests redirect that here.
_home = tempfile.mkdtemp(prefix='molinete-test-')
import platform  # noqa: E402
platform.node = lambda: 'raspitest'
