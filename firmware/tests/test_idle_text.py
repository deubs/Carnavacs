import datetime

import device_config


def test_idle_text_shows_the_season_year(monkeypatch):
    monkeypatch.delenv('IDLE_TEXT', raising=False)
    assert device_config.idle_text(datetime.date(2026, 12, 12)) == 'CARNAVAL 2027'
    assert device_config.idle_text(datetime.date(2027, 2, 14)) == 'CARNAVAL 2027'
    assert device_config.idle_text(datetime.date(2027, 5, 31)) == 'CARNAVAL 2027'
    assert device_config.idle_text(datetime.date(2027, 6, 1)) == 'CARNAVAL 2028'


def test_idle_text_can_be_configured(monkeypatch):
    monkeypatch.setenv('IDLE_TEXT', 'NOCHE DE REINA')
    assert device_config.idle_text() == 'NOCHE DE REINA'
