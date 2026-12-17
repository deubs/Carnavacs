"""Text for the HD44780 LCD: 16 printable ASCII characters per line.

The display only takes byte values; ``ord('…')`` or ``ord('ñ')`` would fail or print garbage,
and API messages may carry accents or an ellipsis. Everything written to the LCD goes through
:func:`to_lcd` first.
"""
import unicodedata

LCD_WIDTH = 16

_REPLACEMENTS = {'…': '.', 'º': 'o', 'ª': 'a', '–': '-', '—': '-', '“': '"', '”': '"', '‘': "'", '’': "'"}


def to_lcd(message, width=LCD_WIDTH):
    """Return ``message`` as exactly ``width`` printable ASCII characters (padded with spaces)."""
    text = '' if message is None else str(message)
    text = ''.join(_REPLACEMENTS.get(c, c) for c in text)
    # Ñ -> N, á -> a: decompose, then drop what is not ASCII.
    text = unicodedata.normalize('NFKD', text).encode('ascii', 'ignore').decode('ascii')
    text = ''.join(c if 32 <= ord(c) < 127 else ' ' for c in text)
    return text[:width].ljust(width)
