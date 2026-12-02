import hashlib
import json
import re
import sys
import time
from pathlib import Path

import requests
from huggingface_hub import HfApi, hf_hub_url

from checkpoints import FILES, MODELS, MODES, checkpoint_source, complete
from ui_language import tr


def report(label: str, done: int, total: int, rate: float = 0) -> None:
    print("QWEN_BYTES: " + json.dumps(
        dict(file=label, done=done, total=total, rate=rate)
    ), flush=True)


def fetch(session, url, target, info, label, completed, total):
    size = info.size
    if target.is_file() and target.stat().st_size == size:
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    partial = target.with_suffix(target.suffix + ".part")
    offset = partial.stat().st_size if partial.is_file() else 0
    if offset > size:
        offset = 0
    if offset < size:
        headers = {"Accept-Encoding": "identity"}
        if offset:
            headers["Range"] = f"bytes={offset}-"
        with session.get(url, headers=headers, stream=True, timeout=(15, 120)) as response:
            response.raise_for_status()
            if response.status_code == 206:
                match = re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", response.headers.get("Content-Range", ""))
                if match is None or int(match[1]) != offset or int(match[3]) != size:
                    raise RuntimeError(tr("Недопустимый диапазон файла: {}", "Invalid byte range for {}", label))
            elif response.status_code == 200:
                offset = 0
            else:
                raise RuntimeError(tr("Неожиданный ответ для файла: {}", "Unexpected response for {}", label))
            done = initial = offset
            started = last_report = time.monotonic()
            report(label, completed + done, total)
            with partial.open("ab" if offset else "wb") as stream:
                for block in response.iter_content(chunk_size=1024 * 1024):
                    if done + len(block) > size:
                        raise RuntimeError(tr("Размер файла превышает ожидаемый: {}", "File exceeded the expected size: {}", label))
                    stream.write(block)
                    done += len(block)
                    now = time.monotonic()
                    if now - last_report >= 0.4:
                        report(label, completed + done, total, (done - initial) / (now - started))
                        last_report = now
            if done != size:
                raise RuntimeError(tr("Файл загружен частично: {}", "File was only partially downloaded: {}", label))

    print("QWEN_STAGE: " + tr("Проверка · {}", "Verifying · {}", label), flush=True)
    with partial.open("rb") as stream:
        if info.lfs:
            actual = hashlib.file_digest(stream, "sha256").hexdigest()
            expected = info.lfs.sha256
        else:
            blob = hashlib.sha1(f"blob {size}\0".encode(), usedforsecurity=False)
            actual = hashlib.file_digest(stream, lambda: blob).hexdigest()
            expected = info.blob_id
    if actual != expected:
        partial.unlink()
        raise RuntimeError(tr("Контрольная сумма файла не совпала: {}", "Checksum mismatch for {}", label))
    partial.replace(target)


def download(root: Path, keys: list[str]) -> None:
    owner = root / ".qwen-managed"
    if root.exists() and not owner.is_file() and any(root.iterdir()):
        raise RuntimeError(tr("Каталог не принадлежит студии: {}", "This folder is not managed by the studio: {}", root))
    root.mkdir(parents=True, exist_ok=True)
    owner.touch()
    with requests.Session() as session:
        for key in dict.fromkeys(keys):
            repo = MODELS[key]
            if checkpoint_source(repo) != repo:
                continue
            name, revision = MODES[key]
            print(f"QWEN_STAGE: {name}", flush=True)
            directory = root / repo.split("/")[-1]
            info = HfApi().model_info(repo, revision=revision, files_metadata=True, token=False)
            metadata = {file.rfilename: file for file in info.siblings}
            total = sum(metadata[file].size for file in FILES)
            completed = 0
            for file in FILES:
                label = f"{name} · {file}"
                url = hf_hub_url(repo, file, revision=revision)
                fetch(session, url, directory / file, metadata[file], label, completed, total)
                completed += metadata[file].size
                report(label, completed, total)
            if not complete(directory):
                raise RuntimeError(tr("В модели {} отсутствуют необходимые файлы.", "Model {} is missing required files.", name))
            (directory / ".installed-revision").write_text(revision)


if __name__ == "__main__":
    download(Path(sys.argv[1]), sys.argv[2:])
