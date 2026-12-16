import logging
import requests

log = logging.getLogger('dashboard.notifications.slack')

LEVEL_COLORS = {
    'critical': '#dc3545',
    'warning': '#ffc107',
    'info': '#28a745',
}


class SlackChannel:
    def __init__(self, webhook_url):
        self.webhook_url = webhook_url

    def send(self, title, body, level):
        color = LEVEL_COLORS.get(level, '#6c757d')
        resp = requests.post(self.webhook_url, json={
            'attachments': [{
                'color': color,
                'title': title,
                'text': body,
            }]
        }, timeout=10)
        if not resp.ok:
            log.warning("Slack send failed: HTTP %s %s", resp.status_code, resp.text[:200])
