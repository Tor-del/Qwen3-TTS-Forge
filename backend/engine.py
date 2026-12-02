import gc
import os
import re
import shutil
import subprocess
from pathlib import Path
from threading import Event

from checkpoints import CUSTOM_MODELS, DESIGN, MODELS, RUSSIAN_STRESS, checkpoint_source
from ui_language import tr
SPEAKERS = ("Vivian", "Serena", "Uncle_Fu", "Dylan", "Eric", "Ryan", "Aiden", "Ono_Anna", "Sohee")
LANGUAGES = ("Auto", "Russian", "English", "Chinese", "Japanese", "Korean", "German",
             "French", "Portuguese", "Spanish", "Italian")
FORMATS = {
    "wav": ("audio/wav", ["-c:a", "pcm_s16le", "-rf64", "auto"]),
    "mp3": ("audio/mpeg", ["-c:a", "libmp3lame", "-q:a", "2"]),
    "flac": ("audio/flac", ["-c:a", "flac"]),
    "opus": ("audio/ogg", ["-c:a", "libopus"]),
    "aac": ("audio/aac", ["-c:a", "aac", "-b:a", "128k"]),
    "pcm": ("application/octet-stream", ["-c:a", "pcm_s16le", "-f", "s16le"]),
}
SENTENCE_END = re.compile(r"""[.!?…。！？]+["'»”)]*(?=\s|$)|[。！？]|\n\s*\n""")


class Canceled(Exception):
    pass


def split_text(text: str, limit: int = 280, first_limit: int | None = None) -> list[str]:
    """Prefer sentence boundaries, then whitespace, then a hard split."""
    chunks = []
    start = 0
    while start < len(text):
        chunk_limit = (first_limit or limit) if not chunks else limit
        end = min(start + chunk_limit, len(text))
        if end < len(text):
            boundaries = [match.end() for match in SENTENCE_END.finditer(text, start, end + 1)
                          if start + chunk_limit // 3 <= match.end() <= end]
            if boundaries:
                end = boundaries[-1]
            else:
                spaces = [match.start() for match in re.finditer(r"\s", text[start:end])]
                if spaces and spaces[-1] >= chunk_limit // 3:
                    end = start + spaces[-1]
        chunk = text[start:end].strip()
        if chunk:
            chunks.append(chunk)
        start = end
    return chunks


def check_cancel(cancel: Event) -> None:
    if cancel.is_set():
        raise Canceled()


def ffmpeg(*args: str) -> list[str]:
    binary = os.environ.get("QWEN_FFMPEG") or shutil.which("ffmpeg")
    if not binary:
        raise RuntimeError(tr("FFmpeg не найден. Добавьте ffmpeg.exe в PATH или задайте QWEN_FFMPEG.",
                              "FFmpeg was not found. Add ffmpeg.exe to PATH or set QWEN_FFMPEG."))
    return [binary, "-hide_banner", "-loglevel", "error", "-nostdin", *args]


def decode_reference(path: Path):
    import numpy as np

    rate = 24000
    result = subprocess.run(
        ffmpeg("-protocol_whitelist", "file,pipe",
               "-format_whitelist", "wav,mp3,flac,mov,ogg,aac,matroska,webm,aiff",
               "-i", str(path), "-t", "60.1", "-vn",
               "-ac", "1", "-ar", str(rate), "-f", "f32le", "pipe:1"),
        capture_output=True, timeout=30, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    if result.returncode:
        raise ValueError(tr("Не удалось прочитать аудиозапись для клонирования.", "Could not read the voice sample."))
    samples = np.frombuffer(result.stdout, dtype="<f4").copy()
    if not rate <= len(samples) <= 60 * rate:
        raise ValueError(tr("Длительность записи должна быть от 1 до 60 секунд.", "Voice samples must be 1 to 60 seconds long."))
    return samples, rate


def encode_audio(raw: Path, result: Path, rate: int, format_name: str, speed: float,
                 cancel: Event) -> None:
    filters = []
    while speed < 0.5:
        filters.append("atempo=0.5")
        speed *= 2
    while speed > 2:
        filters.append("atempo=2")
        speed /= 2
    if speed != 1:
        filters.append(f"atempo={speed}")
    filter_args = ["-af", ",".join(filters)] if filters else []
    with raw.with_suffix(".log").open("w+b") as errors:
        with subprocess.Popen(
            ffmpeg("-f", "s16le", "-ar", str(rate), "-ac", "1", "-i", str(raw),
                   *filter_args, *FORMATS[format_name][1], str(result)),
            stderr=errors, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        ) as process:
            while process.poll() is None:
                if cancel.wait(0.15):
                    process.kill()
                    process.wait()
                    raise Canceled()
            if process.returncode:
                errors.seek(0)
                raise RuntimeError(errors.read(8192).decode(errors="replace").strip())


class Engine:
    """One model at a time. The server serializes all access to this object."""

    def __init__(self):
        self.model = None
        self.model_id = None

    def load(self, model_id, progress):
        import torch
        from qwen_tts import Qwen3TTSModel

        if self.model_id != model_id:
            self.model = self.model_id = None
            gc.collect()
            cuda = torch.cuda.is_available()
            if cuda:
                torch.cuda.empty_cache()
            dtype = torch.float32
            if cuda and torch.cuda.is_bf16_supported(including_emulation=False):
                dtype = torch.bfloat16
            elif cuda and not model_id.endswith("-0.6b") and model_id != RUSSIAN_STRESS:
                dtype = torch.float16
            progress("loading", None, None)
            self.model = Qwen3TTSModel.from_pretrained(
                checkpoint_source(MODELS[model_id]), device_map="cuda:0" if cuda else "cpu",
                dtype=dtype, attn_implementation="sdpa",
            )
            self.model_id = model_id
        return self.model

    def audio_parts(self, request, reference, chunks, cancel: Event, progress):
        import numpy as np

        model_id = request.model
        prompt = None
        ref_recording = decode_reference(reference) if reference else None
        check_cancel(cancel)
        if ref_recording is not None:
            model = self.load(model_id, progress)
            prompt = model.create_voice_clone_prompt(
                ref_audio=ref_recording, ref_text=request.reference_text,
                x_vector_only_mode=not request.reference_text,
            )
            del model

        rate = None
        for index, chunk in enumerate(chunks):
            check_cancel(cancel)
            mode = request.base_model if model_id == DESIGN and prompt is not None else model_id
            model = self.load(mode, progress)
            check_cancel(cancel)
            progress("synthesizing", index, len(chunks))
            args = dict(text=chunk, language=request.language)
            if mode in CUSTOM_MODELS:
                waves, sample_rate = model.generate_custom_voice(
                    **args, speaker=request.voice, instruct=request.instructions,
                )
            elif mode == DESIGN:
                waves, sample_rate = model.generate_voice_design(
                    **args, instruct=request.instructions,
                )
            else:
                waves, sample_rate = model.generate_voice_clone(**args, voice_clone_prompt=prompt)
            del model
            check_cancel(cancel)
            samples = np.asarray(waves[0]).reshape(-1)
            if not samples.size or not np.isfinite(samples).all():
                raise RuntimeError(tr("Модель вернула пустой или повреждённый фрагмент.",
                                      "The model generated an empty or invalid audio part."))
            if rate is None:
                rate = sample_rate
            elif rate != sample_rate:
                raise RuntimeError(tr("Модели вернули фрагменты с разной частотой дискретизации.",
                                      "The models generated audio parts with different sample rates."))
            pcm = (np.clip(samples, -1, 1) * 32767).astype("<i2").tobytes()
            yield rate, (bytes(round(rate * 0.14) * 2) + pcm if index else pcm)
            if mode == DESIGN and len(chunks) > 1:
                base = self.load(request.base_model, progress)
                check_cancel(cancel)
                prompt = base.create_voice_clone_prompt(
                    ref_audio=(samples, sample_rate), ref_text=chunk,
                )
                del base
    def synthesize(self, request, reference, directory: Path, cancel: Event, progress) -> Path:
        ffmpeg()
        chunks = split_text(request.input)
        raw = directory / "samples.raw"
        result = directory / f"speech.{request.response_format}"
        with raw.open("wb") as stream:
            for rate, pcm in self.audio_parts(request, reference, chunks, cancel, progress):
                stream.write(pcm)
        check_cancel(cancel)
        progress("encoding", len(chunks), len(chunks))
        encode_audio(raw, result, rate, request.response_format, request.speed, cancel)
        raw.unlink()
        return result
