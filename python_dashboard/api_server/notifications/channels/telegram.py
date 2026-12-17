import logging
import requests

log = logging.getLogger('dashboard.notifications.telegram')


def _escape_md(text):
    for ch in ('\\', '_', '*', '`', '['):
        text = text.replace(ch, '\\' + ch)
    return text


class TelegramChannel:
    def __init__(self, bot_token, chat_id):
        self.bot_token = bot_token
        self.chat_id = chat_id
        self._url = f"https://api.telegram.org/bot{bot_token}/sendMessage"

    def send(self, title, body, level):
        text = f"*{_escape_md(str(title))}*\n{_escape_md(str(body))}"
        resp = requests.post(self._url, json={
            'chat_id': self.chat_id,
            'text': text,
            'parse_mode': 'Markdown',
        }, timeout=10)
        if not resp.ok:
            log.warning("Telegram send failed: HTTP %s %s", resp.status_code, resp.text[:200])
