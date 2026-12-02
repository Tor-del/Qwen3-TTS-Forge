import asyncio
import base64
import binascii
import hmac
import ipaddress
import logging
import os
import shutil
import socket
import tempfile
from contextlib import contextmanager
from pathlib import Path
from threading import Event
from uuid import UUID

import uvicorn
from fastapi import Depends, FastAPI, Header, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import FileResponse, JSONResponse, StreamingResponse
from pydantic import BaseModel, ConfigDict, Field, model_validator
from starlette.background import BackgroundTask

from checkpoints import CLONE, CLONE_MODELS, CUSTOM, CUSTOM_MODELS, DESIGN, MODELS, RUSSIAN_STRESS, checkpoint_source
from engine import Canceled, Engine, FORMATS, LANGUAGES, SPEAKERS, check_cancel, split_text
from ui_language import tr
from saved_voices import PREFIX as SAVED_VOICE_PREFIX, find_voice, list_voices

internal = os.environ.get("QWEN_INTERNAL_ENGINE") == "1"
public_api_key = os.environ.get("QWEN_API_KEY")
api_pcm_streaming = False
app = FastAPI(title="Qwen3 TTS Forge")
studio_app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None) if internal else app
engine = Engine()
inference_lock = asyncio.Lock()
jobs = {}
stream_tasks = set()
logger = logging.getLogger("uvicorn.error")
ALIASES = {"tts-1": CUSTOM, "tts-1-hd": CUSTOM, "gpt-4o-mini-tts": CUSTOM}
VOICE_ALIASES = dict(zip(
    ("alloy", "ash", "ballad", "coral", "echo", "fable", "nova",
     "onyx", "sage", "shimmer", "verse", "marin", "cedar"),
    ("Vivian", "Ryan", "Dylan", "Vivian", "Aiden", "Eric", "Ono_Anna",
     "Uncle_Fu", "Sohee", "Serena", "Ryan", "Serena", "Aiden"),
))


class SpeechRequest(BaseModel):
    model_config = ConfigDict(str_strip_whitespace=True)
    model: str
    input: str = Field(min_length=1)
    voice: str | None = None
    instructions: str | None = Field(default=None, max_length=4000)
    response_format: str = "mp3"
    speed: float = Field(default=1.0, ge=0.25, le=4.0)
    stream_format: str = "audio"
    language: str = "Auto"
    reference_audio: str | None = Field(default=None, max_length=28_000_000)
    reference_text: str | None = Field(default=None, max_length=12000)
    base_model: str = CLONE

    @property
    def saved_voice(self):
        return self.voice if self.voice and self.voice.startswith(SAVED_VOICE_PREFIX) else None

    @model_validator(mode="after")
    def validate_options(self):
        self.model = ALIASES.get(self.model, self.model)
        if self.model not in MODELS:
            raise ValueError(tr("Доступные модели: {}", "Available models: {}", ", ".join(MODELS)))
        languages = {language.lower(): language for language in LANGUAGES}
        if self.language.lower() not in languages:
            raise ValueError(tr("Доступные языки: {}", "Available languages: {}", ", ".join(LANGUAGES)))
        self.language = languages[self.language.lower()]
        self.response_format = self.response_format.lower()
        if self.response_format not in FORMATS:
            raise ValueError(tr("Доступные форматы: {}", "Available formats: {}", ", ".join(FORMATS)))
        if self.stream_format != "audio":
            raise ValueError(tr("Для stream_format доступно значение audio.", "The supported stream_format is audio."))
        if self.saved_voice:
            if self.model not in CUSTOM_MODELS | CLONE_MODELS or self.reference_audio is not None or self.reference_text is not None:
                raise ValueError(tr("Для сохранённого голоса укажите его ID в поле voice без отдельного образца.",
                                    "Use the saved voice ID in voice without a separate reference sample."))
            return self
        if self.model in CUSTOM_MODELS:
            voices = {speaker.lower(): speaker for speaker in SPEAKERS}
            voices.update(VOICE_ALIASES)
            self.voice = voices.get((self.voice or "Vivian").lower())
            if self.voice is None:
                raise ValueError(tr("Доступные голоса: {}", "Available voices: {}", ", ".join(SPEAKERS)))
        if self.model == DESIGN and not self.instructions:
            raise ValueError(tr("Опишите голос в поле instructions.", "Enter a voice description in instructions."))
        if self.base_model not in CLONE_MODELS:
            raise ValueError(tr("Для base_model выберите модель Base.", "Choose a Base model for base_model."))
        if self.model in CLONE_MODELS and not self.reference_audio:
            raise ValueError(tr("Передайте образец голоса в поле reference_audio.", "Provide a voice sample in reference_audio."))
        return self


def authorize_key(key, authorization):
    if not key or not hmac.compare_digest(
        (authorization or "").encode(), f"Bearer {key}".encode()
    ):
        raise HTTPException(401, tr("Укажите действующий ключ Bearer.", "Provide a valid Bearer key."),
                            headers={"WWW-Authenticate": "Bearer"})


def authorize(request: Request, authorization: str | None = Header(default=None)):
    if internal and (api_host is None or (api_host == "127.0.0.1" and
            (request.client is None or not ipaddress.ip_address(request.client.host).is_loopback))):
        raise HTTPException(403, tr("Подключение недоступно для выбранного режима API.", "The current API mode does not allow this connection."))
    authorize_key(public_api_key if internal else os.environ.get("QWEN_API_KEY"), authorization)


def authorize_studio(authorization: str | None = Header(default=None)):
    authorize_key(os.environ.get("QWEN_STUDIO_KEY" if internal else "QWEN_API_KEY"), authorization)


@studio_app.exception_handler(HTTPException)
@app.exception_handler(HTTPException)
async def http_error(_request, exc):
    return JSONResponse(
        {"error": {"message": exc.detail, "type": "server_error" if exc.status_code >= 500
                   else "invalid_request_error"}},
        status_code=exc.status_code, headers=exc.headers,
    )


@studio_app.exception_handler(RequestValidationError)
@app.exception_handler(RequestValidationError)
async def validation_error(_request, exc):
    problem = exc.errors()[0]
    return JSONResponse(
        {"error": {"message": problem["msg"], "type": "invalid_request_error",
                   "param": ".".join(str(item) for item in problem["loc"][1:]) or None}},
        status_code=400,
    )


@app.get("/v1/models", dependencies=[Depends(authorize)])
async def models():
    return {"object": "list", "data": [
        {"id": model, "object": "model", "created": 0, "owned_by": "qwen"} for model in MODELS
    ]}


@app.get("/v1/audio/voices", dependencies=[Depends(authorize)])
def voices():
    return {"object": "list", "data": list_voices()}


@studio_app.get("/studio/checkpoints", dependencies=[Depends(authorize_studio)])
async def checkpoints():
    return {key: (source if (source := checkpoint_source(repo)) != repo else None)
            for key, repo in MODELS.items()}


@studio_app.get("/studio/health", dependencies=[Depends(authorize_studio)])
async def health():
    return {"ready": True}


@studio_app.get("/studio/jobs/{job_id}", dependencies=[Depends(authorize_studio)])
async def job_status(job_id: UUID):
    job = jobs.get(job_id)
    if job is None:
        raise HTTPException(404, tr("Задача не найдена.", "Job not found."))
    return job["progress"]


async def watch_disconnect(request: Request, cancel: Event):
    while not await request.is_disconnected():
        await asyncio.sleep(0.25)
    cancel.set()


def speech_reference(payload, directory, saved_sample=None):
    reference = saved_sample
    if payload.model in CLONE_MODELS and reference is None:
        try:
            data = base64.b64decode(payload.reference_audio, validate=True)
        except (ValueError, binascii.Error) as exc:
            raise ValueError(tr("Передайте аудио в формате Base64.", "Provide the audio as Base64.")) from exc
        if len(data) > 20 * 1024 * 1024:
            raise ValueError(tr("Максимальный размер образца — 20 МБ.", "Voice samples can be up to 20 MB."))
        reference = directory / "reference.audio"
        reference.write_bytes(data)
    return reference


def run_speech(payload, directory, cancel, progress, saved_sample=None):
    reference = speech_reference(payload, directory, saved_sample)
    return engine.synthesize(payload, reference, directory, cancel, progress)


async def stream_pcm(payload, chunks, saved_sample, progress, cancel, job_id):
    requested = asyncio.Event()
    result = asyncio.Queue()

    async def produce():
        try:
            async with inference_lock:
                check_cancel(cancel)
                with tempfile.TemporaryDirectory(prefix="qwen-tts-") as directory:
                    reference = await asyncio.to_thread(speech_reference, payload, Path(directory), saved_sample)
                    parts = engine.audio_parts(payload, reference, chunks, cancel, progress)
                    try:
                        while True:
                            await requested.wait()
                            requested.clear()
                            check_cancel(cancel)
                            part = await asyncio.to_thread(next, parts, None)
                            if part is not None and part[0] != 24_000:
                                raise RuntimeError("The streaming output must be mono PCM at 24 kHz")
                            result.put_nowait(part)
                            if part is None:
                                return
                    finally:
                        parts.close()
        except Canceled:
            result.put_nowait(None)
        except Exception as error:
            result.put_nowait(error)
        finally:
            jobs.pop(job_id, None)

    task = asyncio.create_task(produce())
    stream_tasks.add(task)
    task.add_done_callback(stream_tasks.discard)
    try:
        while True:
            requested.set()
            part = await result.get()
            if part is None:
                return
            if isinstance(part, Exception):
                raise part
            yield part[1]
    finally:
        cancel.set()
        requested.set()


@studio_app.post("/studio/speech", dependencies=[Depends(authorize_studio)])
@app.post("/v1/audio/speech", dependencies=[Depends(authorize)])
async def speech(payload: SpeechRequest, request: Request,
                 x_qwen_job_id: UUID | None = Header(default=None)):
    if x_qwen_job_id is not None and x_qwen_job_id in jobs:
        raise HTTPException(409, tr("Задача с таким идентификатором уже выполняется.", "A job with this ID is already running."))
    saved_sample = None
    if payload.saved_voice:
        voice = find_voice(payload.saved_voice)
        if voice is None:
            raise HTTPException(404, tr("Сохранённый голос недоступен через API.", "The saved voice is unavailable through the API."))
        _, saved_sample, transcript = voice
        model = payload.model if payload.model in CLONE_MODELS else CLONE + "-0.6b" if payload.model.endswith("-0.6b") else CLONE
        payload = payload.model_copy(update={"model": model, "reference_text": transcript})
    if payload.model == RUSSIAN_STRESS:
        payload = payload.model_copy(update={"language": "Russian"})
        if checkpoint_source(MODELS[RUSSIAN_STRESS]) == MODELS[RUSSIAN_STRESS]:
            return JSONResponse({"error": {
                "message": tr("Скачайте модель русского с ударениями.", "Download the Russian stress model."),
                "type": "model_not_installed",
                "missing_models": [RUSSIAN_STRESS],
            }}, status_code=409)
    streaming = (api_pcm_streaming and request.scope["path"] == "/v1/audio/speech"
                 and payload.response_format == "pcm" and payload.speed == 1)
    chunks = split_text(payload.input, first_limit=110) if streaming else None
    if os.environ.get("QWEN_REQUIRE_LOCAL_MODELS") == "1":
        required = [payload.model]
        if payload.model == DESIGN and len(chunks if streaming else split_text(payload.input)) > 1:
            required.append(payload.base_model)
        missing = [key for key in required if checkpoint_source(MODELS[key]) == MODELS[key]]
        if missing:
            return JSONResponse({"error": {
                "message": tr("Скачайте недостающие модели на вкладке «Движок».", "Download missing models on the Engine tab."),
                "type": "model_not_installed",
                "missing_models": missing,
            }}, status_code=409)
    cancel = Event()
    job = {}

    def progress(stage, completed, total):
        job["progress"] = {"stage": stage, "completed": completed, "total": total}

    progress("queued", None, None)
    if x_qwen_job_id is not None:
        jobs[x_qwen_job_id] = job
    watch = asyncio.create_task(watch_disconnect(request, cancel))
    directory = None
    success = False
    try:
        if streaming:
            pcm = stream_pcm(payload, chunks, saved_sample, progress, cancel, x_qwen_job_id)
            try:
                first = await anext(pcm)
            except StopAsyncIteration:
                raise Canceled()

            async def audio():
                try:
                    yield first
                    async for part in pcm:
                        yield part
                finally:
                    await pcm.aclose()

            success = True
            return StreamingResponse(audio(), media_type=FORMATS["pcm"][0],
                                     headers={"X-Accel-Buffering": "no"}, background=BackgroundTask(pcm.aclose))
        directory = Path(tempfile.mkdtemp(prefix="qwen-tts-"))
        async with inference_lock:
            if cancel.is_set():
                raise Canceled()
            result = await asyncio.to_thread(run_speech, payload, directory, cancel, progress, saved_sample)
        response = FileResponse(result, media_type=FORMATS[payload.response_format][0],
                                background=BackgroundTask(shutil.rmtree, directory, ignore_errors=True))
        success = True
        return response
    except Canceled:
        raise HTTPException(499, tr("Озвучивание отменено.", "Speech generation canceled."))
    except ValueError as exc:
        raise HTTPException(400, str(exc)) from exc
    except Exception as exc:
        logger.exception("Speech synthesis failed")
        raise HTTPException(500, tr("Сбой синтеза: {}", "Speech generation failed: {}", exc)) from exc
    finally:
        watch.cancel()
        if not streaming:
            jobs.pop(x_qwen_job_id, None)
        if not success and directory is not None:
            shutil.rmtree(directory, ignore_errors=True)


class ApiServer(uvicorn.Server):
    @contextmanager
    def capture_signals(self):
        # The private server owns the process-wide signal handlers.
        yield


def listen(port, host="127.0.0.1"):
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        listener.bind((host, port))
        return listener
    except OSError:
        listener.close()
        raise


api_server = None
api_host = None
api_lock = asyncio.Lock()
api_tasks = set()


class ApiSetting(BaseModel):
    enabled: bool
    network: bool = False
    pcm_streaming: bool = False
    key: str | None = Field(default=None, min_length=1, max_length=256, pattern=r"^[!-~]+$")


async def start_api(port, host):
    listener = listen(port, host)
    server = ApiServer(uvicorn.Config(app, access_log=False, lifespan="off", proxy_headers=False))
    task = asyncio.create_task(server.serve(sockets=[listener]))
    api_tasks.add(task)
    task.add_done_callback(api_tasks.discard)
    while not server.started:
        if task.done():
            listener.close()
            task.result()
            raise OSError(tr("Не удалось запустить API.", "Could not start the API."))
        await asyncio.sleep(0.01)
    return server


if internal:
    @studio_app.put("/studio/api", dependencies=[Depends(authorize_studio)])
    async def set_api(setting: ApiSetting):
        global api_server, api_host, public_api_key, api_pcm_streaming
        async with api_lock:
            host = ("0.0.0.0" if setting.network else "127.0.0.1") if setting.enabled else None
            previous_host = api_host
            previous_key = public_api_key
            public_api_key = setting.key or os.environ.get("QWEN_API_KEY")
            if api_server is not None and host != api_host:
                for listener in api_server.servers:
                    listener.close()
                for connection in tuple(api_server.server_state.connections):
                    connection.shutdown()
                api_server.should_exit = True
                api_server = None
                api_host = None
            if host is not None and api_server is None:
                port = int(os.environ.get("QWEN_PORT", "8765"))
                try:
                    api_server = await start_api(port, host)
                    api_host = host
                except (OSError, SystemExit) as exc:
                    public_api_key = previous_key
                    if previous_host is not None:
                        try:
                            api_server = await start_api(port, previous_host)
                            api_host = previous_host
                        except (OSError, SystemExit):
                            logger.warning("Could not restore the previous API listener")
                    raise HTTPException(409, tr("Не удалось открыть порт API {}: {}", "Could not open API port {}: {}", port, exc),
                                        headers={"X-Qwen-Api-Running": "1" if api_server is not None else "0"}) from exc
            api_pcm_streaming = setting.pcm_streaming
            return {"enabled": api_server is not None}


if __name__ == "__main__":
    if not os.environ.get("QWEN_API_KEY") or (internal and not os.environ.get("QWEN_STUDIO_KEY")):
        raise SystemExit("Configure the engine access keys before startup.")
    os.environ.setdefault("HF_HUB_DOWNLOAD_TIMEOUT", "120")
    if internal:
        with listen(0) as listener:
            print(f"QWEN_ENGINE_PORT={listener.getsockname()[1]}", flush=True)
            uvicorn.Server(uvicorn.Config(studio_app, access_log=False, timeout_graceful_shutdown=5)).run(sockets=[listener])
    else:
        uvicorn.run(app, host="127.0.0.1", port=int(os.environ.get("QWEN_PORT", "8765")),
                    access_log=False, timeout_graceful_shutdown=5)
