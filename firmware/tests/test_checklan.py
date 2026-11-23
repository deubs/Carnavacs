import socket
import checklan


def test_unreachable_host_returns_false_instead_of_raising():
    ok, _ = checklan.checkLAN('192.0.2.1', 0.2)   # TEST-NET: never answers
    assert ok is False


def test_reachable_host_returns_true_and_local_ip():
    server = socket.socket()
    server.bind(('127.0.0.1', 0))
    server.listen()
    port = server.getsockname()[1]
    original = socket.create_connection
    try:
        socket.create_connection = lambda addr, t: original(('127.0.0.1', port), t)
        ok, ip = checklan.checkLAN('anything', 1)
    finally:
        socket.create_connection = original
        server.close()
    assert ok is True and ip == '127.0.0.1'


def test_lan_check_port_follows_the_api_url():
    import device_config
    assert device_config._lan_check_port('http://192.168.40.100') == 80
    assert device_config._lan_check_port('https://api.local') == 443
    assert device_config._lan_check_port('https://api.local:8443/x') == 8443
    assert device_config._lan_check_port('http://192.168.40.244:8080') == 8080
