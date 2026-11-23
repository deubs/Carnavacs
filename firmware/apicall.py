"""Manual check of the API from a turnstile: python3 apicall.py <code>  (read-only Verify)."""
import sys
import uuid
from requests import post, exceptions

from device_config import API_VALIDATE_URL, API_VERIFY_URL, API_TIMEOUT_SECONDS, api_headers

FAILED = {'apistatus': False, 'code': False, 'm1': 'ERROR', 'm2': 'SIN RESPUESTA'}


def processResponse(response):
    result = response.get('result') or {}
    return {'apistatus': bool(response.get('success')) and bool(result),
            'code': bool(result.get('isValid', False)),
            'm1': result.get('m1') or '', 'm2': result.get('m2') or ''}


def _call(url, code, request_id=None):
    headers = api_headers()
    if request_id:
        headers['X-Request-Id'] = request_id
    try:
        response = post(url, params={'code': code}, headers=headers, timeout=API_TIMEOUT_SECONDS)
        if response.status_code == 200:
            return processResponse(response.json())
        print(f"API answered HTTP {response.status_code}")
    except exceptions.Timeout:
        print("The request timed out!")
    except Exception as e:
        print(e)
    return dict(FAILED)


def apicall(code, request_id=None):
    """Validate and burn. Pass the same request_id when retrying the same scan."""
    return _call(API_VALIDATE_URL, code, request_id or uuid.uuid4().hex)


def apicallverify(code):
    return _call(API_VERIFY_URL, code)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("usage: apicall.py <code>")
    print(apicallverify(sys.argv[1]))
