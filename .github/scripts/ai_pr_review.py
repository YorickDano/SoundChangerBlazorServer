#!/usr/bin/env python3
"""Automated AI Pull Request Reviewer powered by GitHub Models (zero external API keys)."""

from __future__ import annotations

import json
import os
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

GITHUB_API = "https://api.github.com"
MODELS_API = "https://models.github.ai/inference/chat/completions"
COMMENT_MARKER = "<!-- ai-pr-review-bot -->"

DEFAULT_MODEL = "openai/gpt-4.1"
FALLBACK_MODEL = "openai/gpt-4.1-mini"

# Keep each prompt safely below GitHub Models free-tier input token limits (~8k tokens).
MAX_CHARS_PER_CHUNK = 12_000
MAX_FILE_PATCH_CHARS = 5_500
MAX_CHUNKS = 5
MAX_AGENTS_MD_CHARS = 2_500

IGNORED_EXTENSIONS = {
    ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".svg",
    ".mp3", ".wav", ".ogg", ".flac", ".mp4", ".webm",
    ".exe", ".dll", ".pdb", ".so", ".dylib", ".zip", ".tar", ".gz",
    ".woff", ".woff2", ".ttf", ".eot",
    ".map", ".lock", ".suo", ".user", ".db", ".db-shm", ".db-wal",
}

IGNORED_FILENAMES = {
    "package-lock.json",
    "yarn.lock",
    "pnpm-lock.yaml",
    "packages.lock.json",
}

IGNORED_PATTERNS = (
    re.compile(r"\.min\.(js|css)$", re.IGNORECASE),
    re.compile(r"(^|/)(bin|obj|node_modules|TestResults)/", re.IGNORECASE),
)

PRIORITY_EXTENSIONS = (
    ".cs", ".razor", ".js", ".ts", ".csproj", ".sln",
    ".yml", ".yaml", ".json", ".css", ".html", ".cshtml",
)


def http_json(
    url: str,
    *,
    method: str = "GET",
    headers: dict[str, str],
    payload: dict[str, Any] | None = None,
    timeout: int = 90,
) -> tuple[int, Any]:
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
            if not raw.strip():
                return resp.status, {
                    "_empty_body": True,
                    "_url": resp.geturl(),
                    "_content_type": resp.headers.get("Content-Type", ""),
                }
            try:
                return resp.status, json.loads(raw)
            except json.JSONDecodeError:
                return resp.status, {
                    "_non_json_body": raw[:600],
                    "_url": resp.geturl(),
                    "_content_type": resp.headers.get("Content-Type", ""),
                }
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(body)
        except json.JSONDecodeError:
            parsed = body
        return exc.code, parsed


def github_headers(token: str) -> dict[str, str]:
    return {
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "ai-pr-review-workflow",
        "Content-Type": "application/json",
    }


def fetch_pr_info(repo: str, pr_number: int, token: str) -> dict[str, Any]:
    status, data = http_json(
        f"{GITHUB_API}/repos/{repo}/pulls/{pr_number}",
        headers=github_headers(token),
    )
    if status != 200 or not isinstance(data, dict):
        raise RuntimeError(f"Failed to fetch PR #{pr_number} (HTTP {status}): {data}")
    return data


def fetch_pr_files(repo: str, pr_number: int, token: str) -> list[dict[str, Any]]:
    files: list[dict[str, Any]] = []
    page = 1
    while True:
        url = f"{GITHUB_API}/repos/{repo}/pulls/{pr_number}/files?per_page=100&page={page}"
        status, data = http_json(url, headers=github_headers(token))
        if status != 200 or not isinstance(data, list):
            raise RuntimeError(f"Failed to fetch PR files page {page} (HTTP {status}): {data}")
        if not data:
            break
        files.extend(data)
        if len(data) < 100:
            break
        page += 1
    return files


def should_ignore(filename: str) -> bool:
    name = filename.rsplit("/", 1)[-1]
    if name in IGNORED_FILENAMES:
        return True
    ext = Path(name).suffix.lower()
    if ext in IGNORED_EXTENSIONS:
        return True
    return any(pattern.search(filename) for pattern in IGNORED_PATTERNS)


def file_priority(file_entry: dict[str, Any]) -> tuple[int, int]:
    filename = file_entry.get("filename", "")
    ext = Path(filename).suffix.lower()
    if filename.endswith("Dockerfile"):
        rank = 0
    elif ext in PRIORITY_EXTENSIONS:
        rank = PRIORITY_EXTENSIONS.index(ext)
    else:
        rank = len(PRIORITY_EXTENSIONS) + 1
    changes = int(file_entry.get("changes", 0))
    return (rank, -changes)


def build_chunks(files: list[dict[str, Any]]) -> tuple[list[list[str]], list[str]]:
    reviewable: list[dict[str, Any]] = []
    skipped: list[str] = []

    for f in files:
        filename = f.get("filename", "")
        patch = f.get("patch")
        if should_ignore(filename) or not patch:
            skipped.append(filename)
            continue
        reviewable.append(f)

    reviewable.sort(key=file_priority)

    chunks: list[list[str]] = []
    current_chunk: list[str] = []
    current_len = 0

    for f in reviewable:
        filename = f["filename"]
        status = f.get("status", "modified")
        additions = f.get("additions", 0)
        deletions = f.get("deletions", 0)
        patch = f["patch"]

        if len(patch) > MAX_FILE_PATCH_CHARS:
            patch = (
                patch[:MAX_FILE_PATCH_CHARS]
                + f"\n... [truncated {len(patch) - MAX_FILE_PATCH_CHARS} chars]"
            )

        block = f"### File: `{filename}` ({status}, +{additions}/-{deletions})\n```diff\n{patch}\n```"

        if current_chunk and current_len + len(block) > MAX_CHARS_PER_CHUNK:
            chunks.append(current_chunk)
            if len(chunks) >= MAX_CHUNKS:
                skipped.append(filename)
                continue
            current_chunk = []
            current_len = 0

        if len(chunks) >= MAX_CHUNKS:
            skipped.append(filename)
            continue

        current_chunk.append(block)
        current_len += len(block)

    if current_chunk and len(chunks) < MAX_CHUNKS:
        chunks.append(current_chunk)

    return chunks, skipped


def load_project_rules() -> str:
    agents_path = Path("AGENTS.md")
    if not agents_path.is_file():
        return ""
    text = agents_path.read_text(encoding="utf-8", errors="replace").strip()
    if len(text) > MAX_AGENTS_MD_CHARS:
        text = text[:MAX_AGENTS_MD_CHARS] + "\n... [truncated]"
    return text


def call_github_models(
    token: str,
    model: str,
    system_prompt: str,
    user_prompt: str,
) -> tuple[str, str]:
    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
        "Content-Type": "application/json",
        "User-Agent": "ai-pr-review-workflow",
    }

    candidates = [model]
    if FALLBACK_MODEL not in candidates:
        candidates.append(FALLBACK_MODEL)

    last_error = ""
    current_user_prompt = user_prompt
    for candidate in candidates:
        for attempt in range(2):
            payload = {
                "model": candidate,
                "messages": [
                    {"role": "system", "content": system_prompt},
                    {"role": "user", "content": current_user_prompt},
                ],
                "temperature": 0.2,
                "max_tokens": 1200,
                "stream": False,
            }
            status, data = http_json(MODELS_API, method="POST", headers=headers, payload=payload)
            if status == 200 and isinstance(data, dict) and "choices" in data:
                choices = data.get("choices") or []
                if choices:
                    content = choices[0].get("message", {}).get("content", "").strip()
                    if content:
                        return content, candidate
            last_error = f"Model {candidate} returned HTTP {status}: {data}"
            print(f"::warning::{last_error}", file=sys.stderr)
            if status == 413 and attempt == 0 and len(current_user_prompt) > 8_000:
                current_user_prompt = current_user_prompt[:8_000] + "\n... [truncated for token limit]"
                continue
            break
        # Only fall back to another model on rate limit, not found, empty/non-JSON, or transient server errors.
        if status not in (200, 404, 413, 429, 500, 502, 503):
            break

    raise RuntimeError(last_error or "GitHub Models returned an empty response")


def upsert_pr_comment(repo: str, pr_number: int, token: str, body: str) -> None:
    headers = github_headers(token)
    existing_id: int | None = None

    page = 1
    while True:
        url = f"{GITHUB_API}/repos/{repo}/issues/{pr_number}/comments?per_page=100&page={page}"
        status, comments = http_json(url, headers=headers)
        if status != 200 or not isinstance(comments, list):
            raise RuntimeError(f"Failed to list PR comments (HTTP {status}): {comments}")
        for c in comments:
            if COMMENT_MARKER in (c.get("body") or ""):
                existing_id = c["id"]
                break
        if existing_id is not None or len(comments) < 100:
            break
        page += 1

    if existing_id is not None:
        status, resp = http_json(
            f"{GITHUB_API}/repos/{repo}/issues/comments/{existing_id}",
            method="PATCH",
            headers=headers,
            payload={"body": body},
        )
        if status not in (200, 201):
            raise RuntimeError(f"Failed to update PR comment {existing_id} (HTTP {status}): {resp}")
        print(f"Updated existing AI review comment #{existing_id}.")
    else:
        status, resp = http_json(
            f"{GITHUB_API}/repos/{repo}/issues/{pr_number}/comments",
            method="POST",
            headers=headers,
            payload={"body": body},
        )
        if status not in (200, 201):
            raise RuntimeError(f"Failed to create PR comment (HTTP {status}): {resp}")
        print(f"Posted new AI review comment #{resp.get('id')}.")


def main() -> int:
    token = os.environ.get("GITHUB_TOKEN", "").strip()
    repo = os.environ.get("GITHUB_REPOSITORY", "").strip()
    pr_raw = os.environ.get("PR_NUMBER", "").strip()
    model = os.environ.get("AI_REVIEW_MODEL", "").strip() or DEFAULT_MODEL

    if not token or not repo or not pr_raw:
        print("Missing required env vars: GITHUB_TOKEN, GITHUB_REPOSITORY, PR_NUMBER", file=sys.stderr)
        return 1

    pr_number = int(pr_raw)
    pr = fetch_pr_info(repo, pr_number, token)
    files = fetch_pr_files(repo, pr_number, token)

    chunks, skipped = build_chunks(files)
    if not chunks:
        print("No reviewable text diffs found in this PR; skipping AI review.")
        return 0

    project_rules = load_project_rules()
    system_prompt = (
        "You are a senior software engineer reviewing a GitHub Pull Request. "
        "Respond in clear, concise English using Markdown.\n\n"
        "Focus ONLY on actionable, high-signal findings:\n"
        "- Bugs, logic errors, edge cases, race conditions, resource/memory leaks\n"
        "- Security vulnerabilities or unsafe handling of inputs/secrets/URLs\n"
        "- Architecture or project-convention violations\n"
        "- Missing error handling or missing test coverage for risky changes\n\n"
        "Avoid nitpicks, formatting comments, or repeating what the diff obviously does. "
        "Group findings by severity: **Critical**, **Major**, **Minor / Suggestions**. "
        "Cite exact file paths and symbols/lines when possible. "
        "If a chunk looks solid with no real issues, say so briefly."
    )
    if project_rules:
        system_prompt += f"\n\nProject context & conventions (from AGENTS.md):\n{project_rules}"

    pr_title = pr.get("title", "")
    pr_body = (pr.get("body") or "")[:1500]
    head_sha = pr.get("head", {}).get("sha", "")[:7]

    sections: list[str] = []
    used_model = model

    for idx, chunk in enumerate(chunks, start=1):
        chunk_header = (
            f"PR #{pr_number}: {pr_title}\n"
            f"Part {idx} of {len(chunks)}\n"
        )
        if idx == 1 and pr_body:
            chunk_header += f"\nPR Description:\n{pr_body}\n"

        user_prompt = chunk_header + "\nDiffs to review:\n\n" + "\n\n".join(chunk)
        review_text, used_model = call_github_models(token, model, system_prompt, user_prompt)
        if len(chunks) > 1:
            sections.append(f"#### Review Batch {idx}/{len(chunks)}\n\n{review_text}")
        else:
            sections.append(review_text)

    body_parts = [
        COMMENT_MARKER,
        f"## AI Code Review (`{used_model}` · commit `{head_sha}`)",
        "",
        "\n\n---\n\n".join(sections),
    ]

    if skipped:
        preview = ", ".join(f"`{name}`" for name in skipped[:15])
        extra = f" (+{len(skipped) - 15} more)" if len(skipped) > 15 else ""
        body_parts.extend([
            "",
            f"<details><summary>Skipped {len(skipped)} file(s) (binary, generated, empty diff, or chunk limit)</summary>\n\n{preview}{extra}\n\n</details>",
        ])

    body_parts.append("\n<sub>Automated review via GitHub Models (free tier).</sub>")
    upsert_pr_comment(repo, pr_number, token, "\n".join(body_parts))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
