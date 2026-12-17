from lcd_text import to_lcd


def test_pads_to_sixteen():
    assert to_lcd('BIENVENIDO') == 'BIENVENIDO      '


def test_cuts_long_text():
    assert to_lcd('ADELANTE - COMPARSA PAPELITOS') == 'ADELANTE - COMPA'


def test_accents_and_ellipsis_become_ascii():
    out = to_lcd('MULTI Ñandú…')
    assert out.rstrip() == 'MULTI Nandu.'
    assert all(32 <= ord(c) < 127 for c in out)


def test_none_and_control_chars():
    assert to_lcd(None) == ' ' * 16
    assert to_lcd('A\tB\nC') == 'A B C' + ' ' * 11


def test_every_char_fits_in_a_byte():
    for text in ['€uro', '日本語', 'zażółć', '\x00\x7f']:
        assert all(ord(c) < 128 for c in to_lcd(text))
