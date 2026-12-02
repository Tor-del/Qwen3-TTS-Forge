import json
import re
from pathlib import Path
from stat import FILE_ATTRIBUTE_REPARSE_POINT, S_ISREG
from uuid import UUID

ROOT = Path(__file__).resolve().parent.parent / "studio-data" / "voices"
PREFIX = "studio-"
EXTENSIONS = {".wav", ".mp3", ".flac", ".m4a", ".ogg", ".opus", ".aac", ".webm", ".aiff"}


def regular(path: Path, *, directory=False):
    info = path.lstat()
    if path.is_symlink() or getattr(info, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT:
        return False
    return path.is_dir() if directory else S_ISREG(info.st_mode)


def find_voice(voice_id: str):
    if re.fullmatch(r"studio-[0-9a-f]{32}", voice_id) is None:
        return None
    folder = ROOT / voice_id[len(PREFIX):]
    try:
        metadata = folder / "voice.json"
        if not regular(folder, directory=True) or not regular(metadata):
            return None
        voice = json.loads(metadata.read_text(encoding="utf-8-sig"))
        if (not isinstance(voice, dict) or voice.get("ApiAvailable", True) is not True
                or UUID(voice["Id"]).hex != folder.name or not isinstance(voice.get("Name"), str)
                or not voice["Name"].strip()):
            return None
        extension = voice.get("Extension")
        if not isinstance(extension, str) or extension.lower() not in EXTENSIONS:
            return None
        sample = folder / ("sample" + extension)
        if not regular(sample) or not 0 < sample.stat().st_size <= 20 * 1024 * 1024:
            return None
        transcript = voice.get("Transcript")
        return voice["Name"], sample, transcript if isinstance(transcript, str) else None
    except (OSError, ValueError, TypeError, KeyError, AttributeError):
        return None


def list_voices():
    voices = []
    if ROOT.is_dir():
        for folder in ROOT.iterdir():
            voice_id = PREFIX + folder.name
            if (voice := find_voice(voice_id)) is not None:
                voices.append({"id": voice_id, "object": "voice", "name": voice[0]})
    return sorted(voices, key=lambda voice: (voice["name"].casefold(), voice["id"]))
