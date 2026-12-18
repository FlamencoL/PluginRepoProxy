#!/usr/bin/env python3
"""Machine-translate the 卫月 main repo's plugin descriptions into Simplified Chinese.

Reads the main repo's pluginmaster.json and translations.json, translates only entries that are
new or whose original text changed, and writes translations.json back. The plugin downloads that
file at runtime.

Uses any OpenAI-compatible chat completions API; by default Google Gemini:
  TRANSLATE_API_KEY   required
  TRANSLATE_ENDPOINT  default: Gemini's OpenAI-compatible endpoint
  TRANSLATE_MODEL     comma-separated models to try in order; default: the two newest stable
                      Gemini Flash-Lite models, then the two newest Flash models
A model that keeps answering 5xx (e.g. 503 overloaded) is replaced by the next one.
Stops early when the free quota runs out or no model is available; the next run continues.
Stops immediately (non-zero exit) when the API answers with something that is not an API response.

translations.json:
  { "<InternalName>": { "Punchline":   { "Original": "...", "Translated": "..." },
                        "Description": { "Original": "...", "Translated": "..." } } }
A field is present only when it has been translated. Text that already contains Chinese is skipped.
"""

import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

SOURCE_URL = "https://raw.githubusercontent.com/Dalamud-DailyRoutines/PluginDistD17/main/pluginmaster.json"
OUTPUT = "translations.json"
DEFAULT_ENDPOINT = "https://generativelanguage.googleapis.com/v1beta/openai"

BATCH_CHARS = 2500          # source characters per request
MAX_REQUESTS = int(os.environ.get("MAX_REQUESTS", "100"))
REQUEST_INTERVAL = float(os.environ.get("REQUEST_INTERVAL", "6"))
FIELDS = ("Punchline", "Description")
CJK = re.compile(r"[\u4e00-\u9fff]")

# System prompt, including the CN term glossary. Edit that file, not this script.
PROMPT_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "translate-prompt.md")

# Optional: entries whose original text matches this regex (case-insensitive) are translated again,
# e.g. after adding a term to the glossary.
RETRANSLATE = os.environ.get("RETRANSLATE", "").strip()


class Fatal(Exception):
    """The API is unusable (bad key, wrong endpoint, service gone): stop the run with an error."""


class QuotaExhausted(Exception):
    """Out of quota for now: keep what we have and continue next run."""


class Unavailable(Exception):
    """The model keeps failing on the server side (e.g. 503 overloaded): try another model."""


def log(msg):
    print(msg, flush=True)


def http_json(url, key=None, body=None, timeout=120):
    headers = {"Accept": "application/json", "User-Agent": "PluginRepoProxy-translate"}
    data = None
    if key:
        headers["Authorization"] = f"Bearer {key}"
    if body is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(body).encode("utf-8")
    req = urllib.request.Request(url, data=data, headers=headers)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        raw = resp.read().decode("utf-8-sig")
    try:
        return json.loads(raw)
    except ValueError:
        raise Fatal(f"{url} returned non-JSON (HTTP {resp.status}): {raw[:200]!r}")


def normalize(text):
    return (text or "").replace("\r\n", "\n").strip()


def version_key(model_id):
    return [int(n) for n in re.findall(r"\d+", model_id)]


def pick_models(endpoint, key):
    """Models to try in order: TRANSLATE_MODEL (comma-separated) or Gemini Flash-Lite, then Flash, newest first."""
    forced = os.environ.get("TRANSLATE_MODEL")
    if forced:
        return [m.strip() for m in forced.split(",") if m.strip()]
    try:
        ids = [m["id"].removeprefix("models/") for m in http_json(f"{endpoint}/models", key)["data"]]
    except urllib.error.HTTPError as e:
        raise Fatal(f"listing models failed: HTTP {e.code}: {e.read().decode('utf-8', 'replace')[:300]}")
    stable = [i for i in ids if i.startswith("gemini") and not re.search(r"preview|exp|tts|image|live|audio|embed", i)]
    models = []
    for kind in ("flash-lite", "flash"):
        candidates = [i for i in stable if re.search(rf"-{kind}(-\d+)?$", i)]
        models += sorted(candidates, key=version_key, reverse=True)[:2]
    if not models:
        raise Fatal(f"no Gemini Flash model found; set TRANSLATE_MODEL. Available: {ids}")
    return models


def collect_work(plugins, translations, retranslate=None):
    """Returns [(InternalName, field, text)] that need (re)translation."""
    work = []
    for p in plugins:
        name = p.get("InternalName")
        if not name:
            continue
        entry = translations.get(name, {})
        for field in FIELDS:
            text = normalize(p.get(field))
            if not text or CJK.search(text):
                continue
            old = entry.get(field)
            if old and old.get("Original") == text and old.get("Translated") and \
                    not (retranslate and retranslate.search(text)):
                continue
            work.append((name, field, text))
    return work


def batches(work):
    batch, size = [], 0
    for item in work:
        if batch and size + len(item[2]) > BATCH_CHARS:
            yield batch
            batch, size = [], 0
        batch.append(item)
        size += len(item[2])
    if batch:
        yield batch


def parse_content(content):
    content = content.strip()
    fenced = re.match(r"^```(?:json)?\s*(.*?)\s*```$", content, re.S)
    return json.loads(fenced.group(1) if fenced else content)


def translate_batch(endpoint, key, model, batch, system_prompt):
    payload = {str(i): item[2] for i, item in enumerate(batch)}
    body = {
        "model": model,
        "temperature": 0.2,
        "response_format": {"type": "json_object"},
        "messages": [
            {"role": "system", "content": system_prompt},
            {"role": "user", "content": json.dumps(payload, ensure_ascii=False)},
        ],
    }

    rate_limited = False
    server_errors = 0
    for attempt in range(4):
        try:
            result = http_json(f"{endpoint}/chat/completions", key, body)
            if "choices" not in result:
                raise Fatal(f"unexpected response: {json.dumps(result)[:300]}")
            out = parse_content(result["choices"][0]["message"]["content"] or "")
            return {int(k): v.strip() for k, v in out.items()
                    if k.isdigit() and int(k) < len(batch) and isinstance(v, str) and v.strip()}
        except urllib.error.HTTPError as e:
            detail = e.read().decode("utf-8", "replace")[:300]
            if e.code == 429:
                # Per-minute limits clear within a minute; a second 429 in a row means the daily quota.
                if rate_limited:
                    raise QuotaExhausted(detail)
                rate_limited = True
                log("rate limited, waiting 60s")
                time.sleep(60)
                continue
            if e.code in (400, 401, 403, 404):
                raise Fatal(f"HTTP {e.code}: {detail}")
            if e.code >= 500:
                server_errors += 1
                if server_errors >= 3:
                    raise Unavailable(f"HTTP {e.code}")
                log(f"{model}: HTTP {e.code}, retrying in {30 * server_errors}s")
                time.sleep(30 * server_errors)
                continue
            log(f"::warning::HTTP {e.code}: {detail}")
        except (urllib.error.URLError, TimeoutError) as e:
            log(f"::warning::{type(e).__name__}: {e}")
        except (KeyError, IndexError, ValueError, AttributeError) as e:
            log(f"::warning::bad model output ({type(e).__name__}: {e})")
        time.sleep(10 * (attempt + 1))
    return {}


def main():
    key = os.environ.get("TRANSLATE_API_KEY")
    if not key:
        sys.exit("::error::secret TRANSLATE_API_KEY is not set")
    endpoint = (os.environ.get("TRANSLATE_ENDPOINT") or DEFAULT_ENDPOINT).rstrip("/")

    plugins = http_json(SOURCE_URL)
    log(f"main repo: {len(plugins)} plugins")

    translations = {}
    if os.path.exists(OUTPUT):
        with open(OUTPUT, encoding="utf-8-sig") as f:
            translations = json.load(f)

    # Drop plugins that left the main repo.
    live = {p.get("InternalName") for p in plugins}
    for name in [n for n in translations if n not in live]:
        del translations[name]

    with open(PROMPT_FILE, encoding="utf-8-sig") as f:
        system_prompt = f.read().strip()

    retranslate = None
    if RETRANSLATE:
        try:
            retranslate = re.compile(RETRANSLATE, re.I)
        except re.error as e:
            raise Fatal(f"RETRANSLATE is not a valid regex: {e}")
        log(f"retranslating entries matching: {RETRANSLATE}")

    work = collect_work(plugins, translations, retranslate)
    log(f"to translate: {len(work)} fields, {sum(len(w[2]) for w in work)} chars")

    done = requests = answered = 0
    error = None
    if work:
        models = pick_models(endpoint, key)
        log(f"models: {', '.join(models)}")
        model = models.pop(0)
        try:
            for batch in batches(work):
                if requests >= MAX_REQUESTS:
                    log(f"request limit ({MAX_REQUESTS}) reached; continuing next run")
                    break
                while True:
                    if requests:
                        time.sleep(REQUEST_INTERVAL)
                    requests += 1
                    try:
                        result = translate_batch(endpoint, key, model, batch, system_prompt)
                        break
                    except Unavailable as e:
                        if not models:
                            raise QuotaExhausted(f"all models unavailable ({e})")
                        log(f"::warning::{model} unavailable ({e}), switching to {models[0]}")
                        model = models.pop(0)
                for i, translated in result.items():
                    name, field, text = batch[i]
                    translations.setdefault(name, {})[field] = {"Original": text, "Translated": translated}
                    done += 1
                answered += 1
                log(f"request {requests} ({model}): {len(result)}/{len(batch)} translated")
                if answered >= 3 and done == 0:
                    raise Fatal("first 3 batches translated nothing")
        except QuotaExhausted as e:
            log(f"::warning::stopping for now, continuing next run: {e}")
        except Fatal as e:
            error = e

    ordered = {k: translations[k] for k in sorted(translations, key=str.lower) if translations[k]}
    if ordered:
        with open(OUTPUT, "w", encoding="utf-8", newline="\n") as f:
            json.dump(ordered, f, ensure_ascii=False, indent=2)
            f.write("\n")

    log(f"translated {done} fields in {requests} requests; {len(ordered)} plugins in file; {len(work) - done} left")
    if error:
        sys.exit(f"::error::{error}")


if __name__ == "__main__":
    try:
        main()
    except Fatal as e:
        sys.exit(f"::error::{e}")
