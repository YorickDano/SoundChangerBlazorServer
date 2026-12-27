#!/usr/bin/env python3
"""Automated AI Pull Request Reviewer powered by Google AI Studio (Gemini API free tier)."""

from __future__ import annotations

import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

GITHUB_API = "https://api.github.com"
GEMINI_API_BASE = "https://generativelanguage.googleapis.com/v1beta/models"
COMMENT_MARKER = "<!-- ai-pr-review-bot -->"

DEFAULT_MODEL = "gemini-3.8-flash"
FALLBACK_MODELS = (
    "gemini-3.6-flash",
    "gemini-3.5-flash-lite",
    "gemini-4-hydrogen",
)

# Gemini Flash/Hydrogen models support large context windows, so most PRs fit in a single request.
MAX_TOTAL_DIFF_CHARS = 80_000
MAX_FILE_PATCH_CHARS = 15_000
MAX_AGENTS_MD_CHARS = 10_000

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
    ".cs", ".razor", ".js", ".ts", ".csproj", ".sln", ".slnx", ".props",
    ".yml", ".yaml", ".json", ".css", ".html", ".cshtml",
)


def http_json(
    url: str,
    *,
    method: str = "GET",
    headers: dict[str, str],
    payload: dict[str, Any] | None = None,
    timeout: int = 180,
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
            parsed = body[:600]
        return exc.code, parsed
    except (TimeoutError, urllib.error.URLError, OSError) as exc:
        return 0, f"Network/timeout error: {exc}"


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


def build_diff_bundle(files: list[dict[str, Any]]) -> tuple[list[str], list[str]]:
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

    blocks: list[str] = []
    total_len = 0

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
        if blocks and total_len + len(block) > MAX_TOTAL_DIFF_CHARS:
            skipped.append(filename)
            continue

        blocks.append(block)
        total_len += len(block)

    return blocks, skipped


def load_project_rules() -> str:
    agents_path = Path("AGENTS.md")
    if not agents_path.is_file():
        return ""
    text = agents_path.read_text(encoding="utf-8", errors="replace").strip()
    if len(text) > MAX_AGENTS_MD_CHARS:
        text = text[:MAX_AGENTS_MD_CHARS] + "\n... [truncated]"
    return text


def extract_gemini_text(data: dict[str, Any]) -> str:
    candidates = data.get("candidates") or []
    if not candidates:
        return ""
    parts = candidates[0].get("content", {}).get("parts") or []
    texts = [
        p.get("text", "")
        for p in parts
        if isinstance(p, dict) and p.get("text") and not p.get("thought")
    ]
    return "\n".join(texts).strip()


def call_gemini(
    api_key: str,
    model: str,
    system_prompt: str,
    user_prompt: str,
) -> tuple[str, str]:
    headers = {
        "x-goog-api-key": api_key,
        "Accept": "application/json",
        "Content-Type": "application/json",
        "User-Agent": "ai-pr-review-workflow",
    }

    candidates = [model]
    for fallback in FALLBACK_MODELS:
        if fallback not in candidates:
            candidates.append(fallback)

    last_error = ""
    for candidate in candidates:
        safe_model = urllib.parse.quote(candidate, safe="")
        url = f"{GEMINI_API_BASE}/{safe_model}:generateContent"
        for use_thinking_level in (True, False):
            generation_config: dict[str, Any] = {
                "temperature": 0.2,
                "maxOutputTokens": 8192,
            }
            if use_thinking_level:
                generation_config["thinkingConfig"] = {"thinkingLevel": "LOW"}

            payload = {
                "systemInstruction": {
                    "parts": [{"text": system_prompt}],
                },
                "contents": [
                    {
                        "role": "user",
                        "parts": [{"text": user_prompt}],
                    }
                ],
                "generationConfig": generation_config,
            }
            status, data = http_json(url, method="POST", headers=headers, payload=payload)
            if status == 200 and isinstance(data, dict):
                text = extract_gemini_text(data)
                if text:
                    return text, candidate
            last_error = f"Model {candidate} returned HTTP {status}: {data}"
            print(f"::warning::{last_error}", file=sys.stderr)
            # Retry the same model without thinkingConfig only if it rejected the parameter with HTTP 400.
            if status == 400 and use_thinking_level:
                continue
            break
        # Do not retry other models on invalid API key / auth failure.
        if status in (401, 403):
            break

    raise RuntimeError(last_error or "Gemini API returned an empty response")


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
    github_token = os.environ.get("GITHUB_TOKEN", "").strip()
    repo = os.environ.get("GITHUB_REPOSITORY", "").strip()
    pr_raw = os.environ.get("PR_NUMBER", "").strip()
    gemini_key = os.environ.get("GEMINI_API_KEY", "").strip()
    model = os.environ.get("AI_REVIEW_MODEL", "").strip() or DEFAULT_MODEL

    if not github_token or not repo or not pr_raw:
        print("Missing required env vars: GITHUB_TOKEN, GITHUB_REPOSITORY, PR_NUMBER", file=sys.stderr)
        return 1

    if not gemini_key:
        print(
            "::warning::GEMINI_API_KEY secret is not configured. "
            "Add it in Settings -> Secrets and variables -> Actions to enable AI PR review."
        )
        return 0

    pr_number = int(pr_raw)
    pr = fetch_pr_info(repo, pr_number, github_token)
    files = fetch_pr_files(repo, pr_number, github_token)

    diff_blocks, skipped = build_diff_bundle(files)
    if not diff_blocks:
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
        "Only report issues you are highly confident are real bugs or risks directly evidenced by the diff — "
        "never guess or make unverified claims about language, library, or database behavior; if unsure, omit it. "
        "Keep the review concise (at most 8 highest-impact findings). "
        "Start with a 2-3 bullet Summary, then group findings by severity: "
        "**Critical**, **Major**, **Minor / Suggestions** (omit empty sections). "
        "Cite exact file paths and symbols/lines when possible. "
        "If the PR looks solid with no real issues, say so briefly."
    )
    if project_rules:
        system_prompt += f"\n\nProject context & conventions (from AGENTS.md):\n{project_rules}"

    pr_title = pr.get("title", "")
    pr_body = (pr.get("body") or "")[:2000]
    head_sha = pr.get("head", {}).get("sha", "")[:7]

    user_prompt = f"PR #{pr_number}: {pr_title}\n"
    if pr_body:
        user_prompt += f"\nPR Description:\n{pr_body}\n"
    user_prompt += "\nChanged files diff:\n\n" + "\n\n".join(diff_blocks)

    review_text, used_model = call_gemini(gemini_key, model, system_prompt, user_prompt)

    body_parts = [
        COMMENT_MARKER,
        f"## AI Code Review (`{used_model}` · commit `{head_sha}`)",
        "",
        review_text,
    ]

    if skipped:
        preview = ", ".join(f"`{name}`" for name in skipped[:15])
        extra = f" (+{len(skipped) - 15} more)" if len(skipped) > 15 else ""
        body_parts.extend([
            "",
            f"<details><summary>Skipped {len(skipped)} file(s) (binary, generated, empty diff, or size limit)</summary>\n\n{preview}{extra}\n\n</details>",
        ])

    body_parts.append("\n<sub>Automated review via Google AI Studio (Gemini API).</sub>")
    upsert_pr_comment(repo, pr_number, github_token, "\n".join(body_parts))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
