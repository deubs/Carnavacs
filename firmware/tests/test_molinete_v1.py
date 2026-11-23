import builtins
import os
import time
from unittest import mock

import pytest

import conftest

# workingdir is hard-coded to /home/pi on Raspberry builds: redirect file creation to a temp dir.
_real_makedirs = os.makedirs
_real_open = builtins.open


def _fix(path):
    return conftest._home + path[len('/home/pi'):] if isinstance(path, str) and path.startswith('/home/pi') else path


with mock.patch('os.makedirs', lambda p, *a, **k: _real_makedirs(_fix(p), *a, **k)), \
     mock.patch('builtins.open', lambda p, *a, **k: _real_open(_fix(p), *a, **k)):
    import molinete_system_v1 as fw


class Resp:
    def __init__(self, status, payload=None):
        self.status_code = status
        self._payload = payload

    def json(self):
        return self._payload


def test_magic_qr_codes_are_gone():
    assert not hasattr(fw, 'checkCode')
    source = open(fw.__file__).read()
    assert '00000000000100000000000' not in source
    assert '11111111111111111111111' not in source


def test_apicall_sends_key_and_request_id(monkeypatch):
    sent = {}

    def fake_post(url, params, headers, timeout):
        sent.update(url=url, params=params, headers=headers, timeout=timeout)
        return Resp(200, {'success': True, 'result': {'isValid': True, 'm1': 'BIENVENIDO', 'm2': 'ADELANTE'}})
    monkeypatch.setattr(fw, 'post', fake_post)

    result = fw.apicall('123', 'scan-1')

    assert result == {'apistatus': True, 'code': True, 'm1': 'BIENVENIDO', 'm2': 'ADELANTE'}
    assert sent['url'] == 'http://api.test/Ticket/Validate'
    assert sent['headers']['X-API-Key'] == 'device-key-for-tests'
    assert sent['headers']['X-Request-Id'] == 'scan-1'


@pytest.mark.parametrize('behaviour', [
    Resp(401), Resp(500), Resp(200, {'success': False, 'message': 'Unexpected Exception', 'result': None}),
    Resp(200, {'success': True, 'result': None}), 'timeout', 'error',
])
def test_every_failure_keeps_the_gate_closed(monkeypatch, behaviour):
    def fake_post(*args, **kwargs):
        if behaviour == 'timeout':
            raise fw.exceptions.Timeout()
        if behaviour == 'error':
            raise ConnectionError('down')
        return behaviour
    monkeypatch.setattr(fw, 'post', fake_post)

    result = fw.apicall('123', 'scan-1')

    assert result['code'] is False
    if not (isinstance(behaviour, Resp) and behaviour.status_code == 200 and behaviour._payload.get('success')):
        assert result['apistatus'] is False
    assert 'ADELANTE' not in result['m2'] and 'BIENVENIDO' not in result['m1']


def test_unlock_times_out_and_locks_again(monkeypatch):
    # Raspberry path: the sensor never reports a passage.
    fw.rasp_sensor_in.pin.state = 1
    start = time.monotonic()
    passed = fw.enableGate()
    assert passed is False
    assert 0.15 < time.monotonic() - start < 2
    assert fw.rasp_relay_out.is_on is False


def test_unlock_ends_when_the_person_passes(monkeypatch):
    fw.rasp_sensor_in.pin.state = 0
    assert fw.enableGate() is True
    assert fw.rasp_relay_out.is_on is False
    fw.rasp_sensor_in.pin.state = 1


def test_scanner_drops_keys_typed_while_paused():
    import queue
    q = queue.Queue()
    pause = fw.PauseDeviceTOKEN()

    def key(code):
        e = mock.Mock(type=fw.ecodes.EV_KEY)
        e.code = code
        return e

    # "1" arrives, processing of the previous code pauses the reader, "2" is typed while paused,
    # then the pause lifts and "34" + Enter arrive: the result must be "34", not "134".
    events = [key(2), 'pause', key(3), 'resume', key(4), key(5), key(28)]
    manager = fw.ScannerManager(q, pause)
    manager.connected = True

    def read_loop():
        for e in events:
            if e == 'pause':
                pause.pauseDevice()
                continue
            if e == 'resume':
                pause.resumeDevice()
                continue
            yield e
        manager.running = False
    manager.device = mock.Mock(read_loop=read_loop)

    with mock.patch.object(fw, 'categorize', lambda e: mock.Mock(keystate=1, scancode=e.code)):
        manager.read_loop()

    assert q.get_nowait() == '34'
    assert q.empty()
