import os
from pathlib import Path

PREFIX = "Qwen/Qwen3-TTS-12Hz-"
MODES = {
    "qwen3-tts-customvoice": ("1.7B-CustomVoice", "0c0e3051f131929182e2c023b9537f8b1c68adfe"),
    "qwen3-tts-voicedesign": ("1.7B-VoiceDesign", "5ecdb67327fd37bb2e042aab12ff7391903235d3"),
    "qwen3-tts-clone": ("1.7B-Base", "fd4b254389122332181a7c3db7f27e918eec64e3"),
    "qwen3-tts-customvoice-0.6b": ("0.6B-CustomVoice", "85e237c12c027371202489a0ec509ded67b5e4b5"),
    "qwen3-tts-clone-0.6b": ("0.6B-Base", "5d83992436eae1d760afd27aff78a71d676296fc"),
}
MODELS = {key: PREFIX + value[0] for key, value in MODES.items()}
RUSSIAN_STRESS = "qwen3-tts-clone-ru-stress"
MODES[RUSSIAN_STRESS] = ("Russian Stress 1.7B", "c16b3af3db3095120efc1ebb73f6522442bcb3b1")
MODELS[RUSSIAN_STRESS] = "siriusfreak/qwen3-tts-12hz-1.7b-ru-stress-cf"
CUSTOM = "qwen3-tts-customvoice"
DESIGN = "qwen3-tts-voicedesign"
CLONE = "qwen3-tts-clone"
CUSTOM_MODELS = {CUSTOM, CUSTOM + "-0.6b"}
CLONE_MODELS = {CLONE, CLONE + "-0.6b", RUSSIAN_STRESS}
FILES = (
    "config.json", "generation_config.json", "merges.txt", "model.safetensors",
    "preprocessor_config.json", "tokenizer_config.json", "vocab.json",
    "speech_tokenizer/config.json", "speech_tokenizer/configuration.json",
    "speech_tokenizer/model.safetensors", "speech_tokenizer/preprocessor_config.json",
)


def complete(folder: Path) -> bool:
    try:
        return all((folder / item).is_file() and (folder / item).stat().st_size for item in FILES)
    except OSError:
        return False


def checkpoint_source(repo: str) -> str:
    from huggingface_hub import constants, try_to_load_from_cache

    root = Path(__file__).resolve().parent.parent
    name = repo.split("/")[-1]
    setting = root / "studio-data" / "model-path.txt"
    chosen = setting.read_text(encoding="utf-8").strip() if setting.is_file() else None
    candidates = [root / ".models" / "checkpoints" / name]
    for custom in (os.environ.get("QWEN_MODEL_DIR"), chosen):
        if custom:
            path = Path(custom)
            candidates.append(path if path.name.casefold() == name.casefold() else path / name)
    for folder in candidates:
        if complete(folder):
            return str(folder)

    managed = root / "studio-data" / "models" / name
    if (managed / ".installed-revision").is_file() and complete(managed):
        return str(managed)

    caches = [constants.HF_HUB_CACHE, Path.home() / ".cache" / "huggingface" / "hub",
              root / ".models" / "hub"]
    workspace = os.environ.get("QWEN_WORKSPACE_ROOT")
    if workspace and Path(workspace) != root:
        sibling = Path(workspace)
        caches.append(sibling / ".models" / "hub")
        previous = sibling / ".models" / "checkpoints" / name
        managed_previous = sibling / "studio-data" / "models" / name
        if complete(previous):
            return str(previous)
        if (managed_previous / ".installed-revision").is_file() and complete(managed_previous):
            return str(managed_previous)
    revision = next((MODES[key][1] for key, source in MODELS.items() if source == repo), None)
    for cache in dict.fromkeys(map(Path, caches)):
        for ref in (None, revision):
            weights = try_to_load_from_cache(repo, "model.safetensors", cache_dir=cache, revision=ref)
            if isinstance(weights, str):
                folder = Path(weights).parent
                if complete(folder):
                    return str(folder)
    return repo
