import json
import os
import subprocess
import sys
from datetime import datetime, timedelta

import pytest

import api_server as srv
from conftest import DEVICE_KEY, EVENT_KEY

DEVICE = {'X-Device-Key': DEVICE_KEY}
EVENT = {'X-Event-Key': EVENT_KEY}
OPERATOR = {'id': 7, 'userName': 'operator', 'name': 'Op Erator', 'roles': ['Operador']}


class FakeResponse:
    def __init__(self, payload, status=200):
        self._payload = payload
        self.status_code = status
        self.ok = 200 <= status < 300

    def json(self):
        return self._payload


@pytest.fixture(autouse=True)
def clean_state(monkeypatch):
    srv.device_health.clear()
    srv.pending_commands.clear()
    srv.connected_devices.clear()
    srv._login_attempts.clear()
    srv.webauthn_store.delete_credentials_for_user('operator')
    for ts in srv.turnstiles:
        ts.update(status='locked', pistol='Off', codes=0)
    monkeypatch.setattr(srv, 'COMMAND_ROLES', set())

    # No test may reach a real API.
    def no_network(*args, **kwargs):
        raise AssertionError('unexpected call to the C# API')
    monkeypatch.setattr(srv, 'api_get', no_network)
    monkeypatch.setattr(srv, 'api_post', no_network)


@pytest.fixture
def client():
    return srv.app.test_client()


@pytest.fixture
def operator(client):
    with client.session_transaction() as sess:
        sess['user'] = dict(OPERATOR)
    return client


# ---------------------------------------------------------------- startup

@pytest.mark.parametrize('missing', ['FLASK_SECRET_KEY', 'CARNAVAL_API_KEY', 'DEVICE_API_KEY', 'API_EVENT_KEY'])
def test_server_refuses_to_start_without_a_secret(missing):
    env = dict(os.environ)
    env[missing] = 'change-me-to-a-random-string' if missing == 'FLASK_SECRET_KEY' else ''
    result = subprocess.run([sys.executable, '-c', 'import api_server'], env=env, capture_output=True, text=True,
                            cwd=os.path.join(os.path.dirname(__file__), '..', 'api_server'))
    assert result.returncode != 0
    assert missing in result.stderr


def _import_server(**overrides):
    env = dict(os.environ, **overrides)
    return subprocess.run([sys.executable, '-c', 'import api_server'], env=env, capture_output=True, text=True,
                          cwd=os.path.join(os.path.dirname(__file__), '..', 'api_server'))


def test_secret_with_an_inline_comment_is_refused():
    # systemd EnvironmentFile keeps "   # comment" as part of the value.
    result = _import_server(DEVICE_API_KEY='x' * 40 + '   # turnstiles send it')
    assert result.returncode != 0
    assert 'DEVICE_API_KEY' in result.stderr and '#' in result.stderr


# ---------------------------------------------------------------- site layout (M17)

def test_builtin_site_layout_is_used_without_a_file():
    assert len(srv.turnstiles) == 22
    assert srv.find_turnstile('TANGO01')['ip'] == '192.168.40.201'
    assert [t['id'] for t in srv.turnstiles] == list(range(1, 23))
    assert any(s['name'] == 'linjack' for s in srv.INFRASTRUCTURE_SERVERS)


def test_site_example_file_matches_the_builtin_layout():
    path = os.path.join(os.path.dirname(__file__), '..', 'deploy', 'site.example.json')
    with open(path) as f:
        pairs, servers = srv.parse_site_config(json.load(f))
    assert pairs == srv.DEFAULT_TURNSTILES
    assert servers == [dict(s, api_key=s.get('api_key') is True) for s in srv.DEFAULT_SERVERS]


@pytest.mark.parametrize('doc', [
    [],
    {'turnstiles': []},
    {'turnstiles': [{'name': 'a'}]},
    {'turnstiles': [{'name': 'a', 'ip': '1'}, {'name': 'A', 'ip': '2'}]},
    {'turnstiles': [{'name': 'a', 'ip': '1'}, {'name': 'b', 'ip': '1'}]},
    {'turnstiles': [{'name': 'a', 'ip': '1'}], 'servers': [{'name': 's', 'ip': '1', 'url': 'file:///etc/passwd'}]},
])
def test_invalid_site_layout_is_rejected(doc):
    with pytest.raises(srv.SiteConfigError):
        srv.parse_site_config(doc)


def test_server_loads_a_site_file(tmp_path):
    site = tmp_path / 'site.json'
    site.write_text(json.dumps({'turnstiles': [{'name': 'gate-a', 'ip': '10.0.0.5'}], 'servers': []}))
    env = dict(os.environ, DASHBOARD_SITE_FILE=str(site))
    code = ('import api_server as s; print(len(s.turnstiles), s.turnstiles[0]["name"], '
            'len(s.INFRASTRUCTURE_SERVERS))')
    result = subprocess.run([sys.executable, '-c', code], env=env, capture_output=True, text=True,
                            cwd=os.path.join(os.path.dirname(__file__), '..', 'api_server'))
    assert result.returncode == 0, result.stderr
    assert result.stdout.split() == ['1', 'gate-a', '0']


def test_server_refuses_a_broken_site_file(tmp_path):
    site = tmp_path / 'site.json'
    site.write_text('{not json')
    result = _import_server(DASHBOARD_SITE_FILE=str(site))
    assert result.returncode != 0
    assert 'DASHBOARD_SITE_FILE' in result.stderr


# ---------------------------------------------------------------- operator routes

@pytest.mark.parametrize('method,path', [
    ('GET', '/dashboard-data'), ('GET', '/fps'),
    ('POST', '/api/commands/tango01'), ('GET', '/api/commands'),
    ('POST', '/api/ticket'), ('GET', '/api/health'), ('GET', '/api/health/tango01'),
    ('POST', '/api/push/subscribe'), ('POST', '/webauthn/register/options'),
])
def test_operator_routes_need_a_login(client, method, path):
    response = client.open(path, method=method, json={'command': 'reboot', 'ticket': '1'})
    assert response.status_code == 401
    assert srv.pending_commands == {}


def test_home_redirects_to_login(client):
    response = client.get('/')
    assert response.status_code == 302
    assert '/login' in response.headers['Location']


def test_device_key_does_not_open_operator_routes(client):
    response = client.post('/api/commands/tango01', json={'command': 'reboot'}, headers=DEVICE)
    assert response.status_code == 401


# ---------------------------------------------------------------- login

def test_login_stores_the_user_but_not_the_api_token(client, monkeypatch):
    sent = {}

    def fake_post(path, **kwargs):
        sent.update(path=path, **kwargs)
        return FakeResponse({'success': True, 'result': {'token': 'jwt-value', 'user': OPERATOR}})
    monkeypatch.setattr(srv, 'api_post', fake_post)

    response = client.post('/login', data={'username': 'operator', 'password': 'pw'})

    assert response.status_code == 302
    assert sent['path'] == '/Auth'
    with client.session_transaction() as sess:
        assert sess['user']['userName'] == 'operator'
        assert 'token' not in sess
        assert 'jwt-value' not in str(dict(sess))


def test_failed_login_shows_one_generic_message(client, monkeypatch):
    monkeypatch.setattr(srv, 'api_post', lambda path, **kw: FakeResponse(
        {'success': False, 'message': 'SqlException: login failed for user sa'}, status=400))

    response = client.post('/login', data={'username': 'x', 'password': 'y'})

    assert response.status_code == 401
    assert b'Invalid credentials' in response.data
    assert b'SqlException' not in response.data
    with client.session_transaction() as sess:
        assert 'user' not in sess


def test_login_is_rate_limited_per_client(client, monkeypatch):
    monkeypatch.setattr(srv, 'api_post', lambda path, **kw: FakeResponse({'success': False}, status=400))
    statuses = [client.post('/login', data={'username': 'x', 'password': 'y'}).status_code
                for _ in range(srv.LOGIN_MAX_ATTEMPTS + 2)]
    assert statuses[:srv.LOGIN_MAX_ATTEMPTS] == [401] * srv.LOGIN_MAX_ATTEMPTS
    assert statuses[-1] == 429


def test_session_cookie_flags(client, monkeypatch):
    monkeypatch.setattr(srv, 'api_post', lambda path, **kw: FakeResponse(
        {'success': True, 'result': {'token': 't', 'user': OPERATOR}}))
    cookie = client.post('/login', data={'username': 'operator', 'password': 'pw'}).headers['Set-Cookie']
    assert 'HttpOnly' in cookie
    assert 'SameSite=Lax' in cookie


def test_forged_session_cookie_is_ignored(client):
    from flask.sessions import SecureCookieSessionInterface
    forged_app = srv.Flask('forged')
    forged_app.secret_key = 'your_secret_key'  # the old hard-coded fallback
    serializer = SecureCookieSessionInterface().get_signing_serializer(forged_app)
    client.set_cookie('session', serializer.dumps({'user': OPERATOR}))
    assert client.get('/dashboard-data').status_code == 401


# ---------------------------------------------------------------- CSRF

def test_cross_site_post_is_refused(operator):
    response = operator.post('/api/commands/tango01', json={'command': 'reboot'},
                             headers={'Origin': 'https://evil.example'})
    assert response.status_code == 403
    assert srv.pending_commands == {}


def test_same_site_post_is_accepted(operator):
    response = operator.post('/api/commands/tango01', json={'command': 'lcd_init'},
                             headers={'Origin': 'http://localhost'})
    assert response.status_code == 200


# ---------------------------------------------------------------- remote commands

def test_operator_queues_a_command_and_the_device_collects_it_once(operator, client):
    response = operator.post('/api/commands/TANGO01', json={'command': 'reboot'})
    assert response.status_code == 200
    assert response.get_json()['delivered'] is False

    assert client.get('/api/commands/tango01').status_code == 401          # no key
    assert client.get('/api/commands/tango01', headers=DEVICE).get_json() == {'command': 'reboot'}
    assert client.get('/api/commands/tango01', headers=DEVICE).get_json() == {'command': None}


def test_stale_command_is_dropped_instead_of_delivered(operator, client):
    operator.post('/api/commands/tango01', json={'command': 'shutdown'})
    old = datetime.now() - timedelta(seconds=srv.COMMAND_TTL_SECONDS + 5)
    srv.pending_commands['tango01']['issued_at'] = old.isoformat()

    assert client.get('/api/commands/tango01', headers=DEVICE).get_json() == {'command': None}


@pytest.mark.parametrize('device,command,expected', [
    ('tango01', 'rm -rf /', 400),
    ('tango01', None, 400),
    ('not-a-device', 'reboot', 404),
])
def test_invalid_commands_are_rejected(operator, device, command, expected):
    assert operator.post(f'/api/commands/{device}', json={'command': command}).status_code == expected
    assert srv.pending_commands == {}


def test_command_roles_restrict_who_may_send(operator, monkeypatch):
    monkeypatch.setattr(srv, 'COMMAND_ROLES', {'administrador'})
    assert operator.post('/api/commands/tango01', json={'command': 'reboot'}).status_code == 403

    with operator.session_transaction() as sess:
        sess['user'] = dict(OPERATOR, roles=['Administrador'])
    assert operator.post('/api/commands/tango01', json={'command': 'reboot'}).status_code == 200


# ---------------------------------------------------------------- device HTTP endpoints

@pytest.mark.parametrize('method,path', [
    ('GET', '/api/hello'), ('GET', '/api/pistol?device=tango01&pistol=On'),
    ('GET', '/api/status?device=tango01&status=unlocked'), ('GET', '/api/code?device=tango01'),
    ('POST', '/api/health'), ('GET', '/api/commands/tango01'),
])
def test_device_routes_need_the_device_key(client, method, path):
    assert client.open(path, method=method, json={'device': 'tango01'}).status_code == 401
    wrong = {'X-Device-Key': 'x' * len(DEVICE_KEY)}
    assert client.open(path, method=method, json={'device': 'tango01'}, headers=wrong).status_code == 401
    assert srv.turnstiles[0]['status'] == 'locked'
    assert srv.device_health == {}


def test_device_status_updates_by_name_and_by_legacy_ip(client):
    assert client.get('/api/status?device=Tango02&status=unlocked', headers=DEVICE).status_code == 200
    assert srv.find_turnstile('tango02')['status'] == 'unlocked'

    assert client.get('/api/pistol?ip=192.168.40.203&pistol=On', headers=DEVICE).status_code == 200
    assert srv.find_turnstile('tango03')['pistol'] == 'On'


@pytest.mark.parametrize('query', ['ip=localhost', 'ip=192.168.40.1', 'ip=', 'device=ghost', 'ip=192.168.40.999'])
def test_unknown_device_is_a_404_not_a_crash(client, query):
    before = [dict(ts) for ts in srv.turnstiles]
    for route in ('status', 'pistol', 'code'):
        assert client.get(f'/api/{route}?{query}', headers=DEVICE).status_code == 404
    assert [dict(ts) for ts in srv.turnstiles] == before


def test_health_report_is_stored_for_known_devices_only(client):
    ok = client.post('/api/health', headers=DEVICE, json={
        'device': 'TANGO01', 'scanner': {'connected': True}, 'system': {'cpu_percent': 12},
        'display': '<img src=x onerror=alert(1)>', 'junk': 'x' * 1000})
    assert ok.status_code == 200
    stored = srv.device_health['tango01']
    assert stored['scanner'] == {'connected': True}
    assert stored['display'] == {}          # wrong type replaced, dashboard code can rely on dicts
    assert 'junk' not in stored
    assert srv.find_turnstile('tango01')['pistol'] == 'On'

    assert client.post('/api/health', headers=DEVICE, json={'device': 'ghost'}).status_code == 404
    assert list(srv.device_health) == ['tango01']


# ---------------------------------------------------------------- ticket events

def test_ticket_event_needs_the_event_key(client):
    assert client.post('/api/ticket-event', json={'status': 'success'}).status_code == 401
    assert client.post('/api/ticket-event', json={'status': 'success'}, headers=DEVICE).status_code == 401


def test_ticket_event_is_broadcast_with_bounded_plain_fields(client, operator):
    browser = srv.socketio.test_client(srv.app, flask_test_client=operator)
    assert browser.is_connected()

    response = client.post('/api/ticket-event', headers=EVENT, json={
        'code': '123', 'device': '192.168.40.201', 'deviceName': '<script>alert(1)</script>',
        'status': '<b>bad</b>', 'message': 'M' * 500, 'gateName': {'nested': 'object'}})
    assert response.status_code == 200

    event = [e for e in browser.get_received() if e['name'] == 'ticket_validated'][0]['args'][0]
    assert event['deviceName'] == 'tango01'      # resolved from the address, not taken from the body
    assert event['status'] == 'invalid'          # unknown status replaced
    assert len(event['message']) == 64
    assert isinstance(event['gateName'], str)


# ---------------------------------------------------------------- Socket.IO

def test_browser_socket_needs_a_session(client):
    assert not srv.socketio.test_client(srv.app, flask_test_client=client).is_connected()


def test_device_socket_needs_the_device_key():
    assert not srv.socketio.test_client(srv.app, namespace='/devices').is_connected('/devices')
    assert not srv.socketio.test_client(srv.app, namespace='/devices', auth={'key': 'wrong'}).is_connected('/devices')
    assert srv.connected_devices == {}


def test_registered_device_receives_commands_and_reports_only_for_itself(operator):
    device = srv.socketio.test_client(srv.app, namespace='/devices', auth={'key': DEVICE_KEY})
    assert device.is_connected('/devices')
    device.emit('register', {'device': 'tango05', 'ip': '192.168.40.205'}, namespace='/devices')
    assert 'tango05' in srv.connected_devices

    # It claims to be another device in the payload: the registration decides, not the payload.
    device.emit('status_change', {'device': 'tango01', 'status': 'unlocked'}, namespace='/devices')
    assert srv.find_turnstile('tango01')['status'] == 'locked'
    assert srv.find_turnstile('tango05')['status'] == 'unlocked'

    response = operator.post('/api/commands/tango05', json={'command': 'lcd_init'})
    assert response.get_json()['delivered'] is True
    received = [e for e in device.get_received('/devices') if e['name'] == 'command']
    assert received[0]['args'][0] == {'command': 'lcd_init'}

    device.disconnect('/devices')
    assert 'tango05' not in srv.connected_devices


def test_unknown_device_cannot_register():
    device = srv.socketio.test_client(srv.app, namespace='/devices', auth={'key': DEVICE_KEY})
    device.emit('register', {'device': 'ghost'}, namespace='/devices')
    assert srv.connected_devices == {}


# ---------------------------------------------------------------- health, passkeys, pages

def test_public_health_hides_system_details(client, monkeypatch):
    monkeypatch.setattr(srv, 'api_get', lambda path, **kw: FakeResponse({}, 200))
    assert set(client.get('/health').get_json()) == {'status', 'timestamp'}
    assert 'system' in client.get('/health', headers=DEVICE).get_json()


def test_passkey_login_options_list_no_credentials(client):
    srv.webauthn_store.save_credential('Y3JlZC1pZC0x', 'cHVibGlj', 0, 'dXNlcg', 'operator')
    options = client.post('/webauthn/login/options').get_json()
    assert options['rpId'] == 'dashboard.test'
    assert not options.get('allowCredentials')
    assert options['userVerification'] == 'required'


def test_passkey_login_with_unknown_credential_fails_generically(client):
    client.post('/webauthn/login/options')
    response = client.post('/webauthn/login/verify', json={'id': 'nope', 'rawId': 'nope'})
    assert response.status_code == 400
    assert response.get_json() == {'success': False, 'error': 'Authentication failed'}


def test_passkey_registration_asks_for_a_discoverable_credential(operator):
    srv.webauthn_store.save_credential('Y3JlZC1pZC0x', 'cHVibGlj', 0, 'dXNlcg', 'operator')
    options = operator.post('/webauthn/register/options').get_json()
    assert [c['id'] for c in options['excludeCredentials']] == ['Y3JlZC1pZC0x']
    assert options['rp']['id'] == 'dashboard.test'
    assert options['authenticatorSelection']['residentKey'] == 'required'
    assert options['user']['name'] == 'operator'


def test_passkeys_are_off_without_fixed_rp_and_origin(client, monkeypatch):
    monkeypatch.setattr(srv, 'PASSKEYS_ENABLED', False)
    assert client.post('/webauthn/login/options').status_code == 501
    assert b'loginWithPasskey()' not in client.get('/login').data


def test_pages_load_no_third_party_resources_and_escape_dynamic_values(operator):
    page = operator.get('/').data.decode()
    assert page.count('https://') == 0 and page.count('http://') == 0
    assert 'vendor/socket.io.js' in page
    assert '${esc(data.deviceName || data.device)}' in page
    assert 'onclick="sendCommand(' not in page
    for name in ('vendor/socket.io.js', 'vendor/html5-qrcode.min.js'):
        assert operator.get(f'/static/{name}').status_code == 200


def test_header_stats_come_from_ticketek(monkeypatch):
    monkeypatch.setattr(srv, 'fetch_current_event', lambda: {'nombre': 'Noche 1'})
    monkeypatch.setattr(srv, 'fetch_event_stats', lambda: {
        'externalUsed': 120, 'ticketekSold': 500, 'ticketekUsed': 118, 'ticketekRemaining': 382,
        'collaboratorUsed': 30, 'collaboratorRemaining': 70, 'gates': []})
    srv.quentro_stats.clear()

    with srv.app.test_request_context('/'):
        data = srv.dashboard_data.__wrapped__()  # skip @login_required

    assert data['stats']['ticketekSold'] == 500
    assert data['stats']['ticketekUsed'] == 118
    assert data['stats']['ticketekRemaining'] == 382
    assert data['stats']['externalUsed'] == 120
    assert data['quentro']['connected'] is False


def test_quentro_box_is_not_contacted_by_default(monkeypatch):
    started = []
    monkeypatch.setattr(srv, 'QUENTRO_BOX_URL', '')
    monkeypatch.setattr(srv.threading, 'Thread',
                        lambda target, **kw: type('T', (), {'start': lambda self: started.append(kw.get('name'))})())
    srv.start_background_tasks()
    assert 'QuentroBox' not in started
    assert 'ServerHealth' in started


def test_health_live_never_calls_api(monkeypatch, client):
    called = []
    monkeypatch.setattr(srv, 'api_get', lambda *a, **kw: called.append(a))
    r = client.get('/health/live')
    assert r.status_code == 200
    assert r.get_json() == {'status': 'alive'}
    assert called == []


def test_check_server_health_marks_503_and_degraded_offline_and_extracts_ticketek(monkeypatch):
    class FakeResp:
        def __init__(self, code, body):
            self.status_code = code
            self._body = body
        def json(self):
            return self._body

    server = {'name': 'API', 'ip': '192.168.40.110', 'url': 'http://api/api/health', 'api_key': True}

    monkeypatch.setattr(srv.requests, 'get', lambda *a, **kw: FakeResp(503, {'status': 'database unreachable'}))
    assert srv.check_server_health(server)['online'] is False

    monkeypatch.setattr(srv.requests, 'get', lambda *a, **kw: FakeResp(200, {
        'result': {'status': 'degraded', 'database': {'connected': False}}
    }))
    assert srv.check_server_health(server)['online'] is False

    monkeypatch.setattr(srv.requests, 'get', lambda *a, **kw: FakeResp(200, {
        'result': {
            'status': 'healthy',
            'database': {'connected': True},
            'ticketek': {'enabled': True, 'showName': 'NOCHE 1', 'lastError': 'TimeoutException'},
        }
    }))
    res = srv.check_server_health(server)
    assert res['online'] is True
    assert res['ticketek']['lastError'] == 'TimeoutException'


def test_socketio_health_event_bound_to_registered_device():
    dev = srv.socketio.test_client(srv.app, namespace='/devices', auth={'key': srv.DEVICE_API_KEY})
    assert dev.is_connected('/devices')
    dev.emit('register', {'device': 'tango05', 'ip': '192.168.40.205'}, namespace='/devices')
    # Spoofing another device name in the payload must write to tango05, not tango06.
    srv.device_health.pop('tango05', None)
    srv.device_health.pop('tango06', None)
    dev.emit('health', {'device': 'tango06', 'scanner': {'connected': True}}, namespace='/devices')
    assert 'tango05' in srv.device_health
    assert 'tango06' not in srv.device_health
    dev.disconnect('/devices')


def test_api_ticket_maps_used_and_handles_null_gate(monkeypatch, operator):
    monkeypatch.setattr(srv, 'fetch_ticket', lambda code: {
        'isValid': False,
        'ticketStatus': {'name': 'Used'},
        'm1': 'INVALIDA',
        'm2': 'USADA-21:47',
        'gate': None,
        'usedDate': '21:47',
        'source': 'Ticketek',
    })
    r = operator.post('/api/ticket', json={'ticket': '123456789012'})
    assert r.status_code == 200
    body = r.get_json()
    assert body['status'] == 'already_used'
    assert body['deviceName'] == 'Ticketek'
    assert body['source'] == 'Ticketek'


def test_push_subscribe_rejects_private_ssrf_and_missing_keys(monkeypatch, operator):
    class FakeWebPush:
        def __init__(self):
            self.added = []
        def add_subscription(self, sub):
            self.added.append(sub)

    fake = FakeWebPush()
    monkeypatch.setattr(srv, 'webpush_channel', fake)

    for bad_endpoint in ('https://127.0.0.1/push', 'https://192.168.40.100/push', 'https://localhost/push', 'http://fcm.googleapis.com/p'):
        r = operator.post('/api/push/subscribe', json={
            'endpoint': bad_endpoint,
            'keys': {'p256dh': 'abc', 'auth': 'def'},
        })
        assert r.status_code == 400

    r = operator.post('/api/push/subscribe', json={'endpoint': 'https://fcm.googleapis.com/fcm/send/123'})
    assert r.status_code == 400

    r = operator.post('/api/push/subscribe', json={
        'endpoint': 'https://fcm.googleapis.com/fcm/send/123',
        'keys': {'p256dh': 'abc', 'auth': 'def'},
    })
    assert r.status_code == 200
    assert len(fake.added) == 1


def test_notification_dispatcher_deduplicates_targets_within_batch():
    from datetime import datetime, timedelta
    from notifications.dispatcher import NotificationDispatcher

    sent = []

    class FakeChannel:
        def send(self, title, body, level):
            sent.append((title, body, level))

    # Avoid spawning the background thread during unit test
    disp = NotificationDispatcher([])
    disp.channels = [FakeChannel()]
    disp._started_at = datetime.now() - timedelta(seconds=120)

    disp.queue_event('device_offline', 'tango01')
    disp.queue_event('device_offline', 'tango01')
    disp.queue_event('device_offline', 'tango02')
    disp._flush()

    assert len(sent) == 1
    title, body, level = sent[0]
    assert '2 Device Offline' in title
    assert body == 'tango01, tango02'
    assert level == 'critical'


def test_telegram_escapes_markdown_in_names(monkeypatch):
    from notifications.channels import telegram as tg

    captured = {}

    class FakeResp:
        ok = True
        status_code = 200
        text = ''

    def fake_post(url, json=None, timeout=None):
        captured['json'] = json
        return FakeResp()

    monkeypatch.setattr(tg.requests, 'post', fake_post)
    ch = tg.TelegramChannel('token', 'chat')
    ch.send('Device_Offline', 'baliza_disca *test*', 'critical')
    assert r'Device\_Offline' in captured['json']['text']
    assert r'baliza\_disca \*test\*' in captured['json']['text']


def test_webpush_channel_persists_subscriptions_in_sqlite(tmp_path):
    from notifications.channels.webpush import WebPushChannel

    db = str(tmp_path / 'webpush.sqlite3')
    ch1 = WebPushChannel('fake-key', {'sub': 'mailto:a@b.com'}, db_path=db)
    sub = {'endpoint': 'https://fcm.googleapis.com/fcm/send/xyz', 'keys': {'p256dh': 'p', 'auth': 'a'}}
    ch1.add_subscription(sub)

    # New instance simulating a pod restart reloads the subscription from SQLite.
    ch2 = WebPushChannel('fake-key', {'sub': 'mailto:a@b.com'}, db_path=db)
    assert len(ch2.subscriptions) == 1
    assert ch2.subscriptions[0]['endpoint'] == sub['endpoint']

    ch2.remove_subscription(sub['endpoint'])
    ch3 = WebPushChannel('fake-key', {'sub': 'mailto:a@b.com'}, db_path=db)
    assert ch3.subscriptions == []
