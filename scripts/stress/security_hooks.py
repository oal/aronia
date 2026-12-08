"""Schemathesis hooks for scripts/stress/security.sh: Aronia' own response checks.

- aronia_problem_shape: every error (4xx/5xx) outside GraphQL is application/problem+json whose `type` matches its
  `code` and whose (code, reason) is one the OpenAPI document publishes in the Problem schema's x-aronia-reasons
  (ReasonCatalog), and it never carries a stack trace.
- aronia_no_secret_echo: no response echoes the credential the request was sent with.

The reason catalog is read from the documents named by ARONIA_OPENAPI_DOCS (colon-separated paths).
"""

import json
import os

import schemathesis

_REASONS = set()
for _path in filter(None, os.environ.get("ARONIA_OPENAPI_DOCS", "").split(":")):
    with open(_path, encoding="utf-8") as _f:
        _doc = json.load(_f)
    for _item in _doc["components"]["schemas"]["Problem"].get("x-aronia-reasons", []):
        _REASONS.add((_item["code"], _item["reason"]))

# Codes without typed reasons (06: internal has none).
_UNTYPED_CODES = {"internal"}


def _is_graphql(case):
    return "/graphql" in case.path


@schemathesis.check
def aronia_problem_shape(ctx, response, case):
    if response.status_code < 400 or _is_graphql(case):
        return None
    media = (response.headers.get("content-type") or [""])
    media = media[0] if isinstance(media, list) else media
    if not media.startswith("application/problem+json"):
        raise AssertionError(f"{response.status_code} without application/problem+json (got {media!r})")
    try:
        body = json.loads(response.text)
    except ValueError as error:
        raise AssertionError(f"{response.status_code}: the problem isn't JSON: {error}")
    code, reason = body.get("code"), body.get("reason")
    if body.get("type") != f"urn:aronia:problem:{code}":
        raise AssertionError(f"the problem's type {body.get('type')!r} doesn't match its code {code!r}")
    if code not in _UNTYPED_CODES and (code, reason) not in _REASONS:
        raise AssertionError(f"undocumented reason {code}/{reason}")
    text = response.text
    if "   at " in text or "Exception:" in text:
        raise AssertionError("the problem carries a stack trace")
    return None


@schemathesis.check
def aronia_no_secret_echo(ctx, response, case):
    request = getattr(response, "request", None)
    auth = (getattr(request, "headers", None) or {}).get("Authorization") or (case.headers or {}).get("Authorization") or ""
    secret = auth.removeprefix("Bearer ").strip()
    if len(secret) > 12 and secret in (response.text or ""):
        raise AssertionError("the response echoes the request's token")
    return None
