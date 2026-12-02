import os


def tr(russian: str, english: str, *values: object) -> str:
    language = os.environ.get("QWEN_UI_LANGUAGE", "ru-RU")
    return (english if language.startswith("en") else russian).format(*values)
