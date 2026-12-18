"""School web assets, page-specific response policies and HTTP cache handling."""
import mimetypes
from pathlib import Path

from aiohttp import ETag, web
from aiohttp.web_response import ContentCoding

from banban_web_asr import web_voice_origin

SECURITY_HEADERS = {
    "Cache-Control": "no-store",
    "X-Content-Type-Options": "nosniff",
    "X-Frame-Options": "DENY",
    "Referrer-Policy": "no-referrer",
}

COMPRESSIBLE_ASSETS = {'.css', '.html', '.js', '.json', '.svg', '.txt'}
FILE_PRECONDITIONS = ('If-Match', 'If-None-Match', 'If-Modified-Since', 'If-Unmodified-Since')


def compress_static(request, response):
    response.headers['Vary'] = 'Accept-Encoding'
    if 'Range' in request.headers:
        return response
    # A FileResponse decides whether it has a body only during prepare().
    # Its streaming gzip writer would emit an empty gzip member even for HEAD or 304.
    if isinstance(response, web.FileResponse) and (
            request.method == 'HEAD' or any(name in request.headers for name in FILE_PRECONDITIONS)):
        return response
    for item in request.headers.get('Accept-Encoding', '').lower().split(','):
        coding, _, parameters = item.strip().partition(';')
        if coding.strip() != 'gzip':
            continue
        try:
            quality = float(parameters.strip().removeprefix('q=')) if parameters else 1
        except ValueError:
            break
        if 0 < quality <= 1:
            response.enable_compression(force=ContentCoding.gzip)
        break
    return response


async def prepare_static_etag(request, response):
    if isinstance(response, web.FileResponse) and response.compression and (tag := response.etag):
        # Dynamically encoded bytes share only a weak validator with the identity representation.
        response.etag = ETag(tag.value, is_weak=True)
        response.headers.pop('Accept-Ranges', None)


def serve_asset(request: web.Request, root: Path, nonce: str) -> web.Response:
    relative = request.match_info.get("path", "") or "index.html"
    if relative in {"reading", "reading/"}:
        relative = "reading/index.html"
    if relative in {"ideas", "homework/classroom"}:
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative + "/").with_query(request.rel_url.query))
    if relative == "ideas/":
        relative = "ideas/index.html"
    if relative.rstrip("/") == "student":
        raise web.HTTPFound(location=request.rel_url.with_path("/card-quiz/student.html").with_query(request.rel_url.query))
    if relative == "homework/classroom/":
        relative = "homework/classroom/index.html"
    if relative.rstrip("/") == "card-quiz":
        relative = "card-quiz/index.html"
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative).with_query(request.rel_url.query))
    elif relative.rstrip("/") in {"card-quiz/phone", "card-quiz/classroom"}:
        relative = relative.rstrip("/") + ".html"
        raise web.HTTPFound(location=request.rel_url.with_path("/" + relative).with_query(request.rel_url.query))
    if relative == "favicon.svg":
        target = root / "favicon.svg"
    elif relative == "index.html":
        target = root / "index.html"
    else:
        target = (root / relative).resolve()
        if root.resolve() not in target.parents or not target.is_file():
            return web.Response(text="Not found", status=404)
    if not target.is_file():
        return web.Response(text="Not found", status=404)
    content_type = mimetypes.guess_type(target.name)[0] or "application/octet-stream"
    if target.suffix.lower() == ".html":
        body = target.read_text(encoding="utf-8").replace("__CSP_NONCE__", nonce).encode("utf-8")
        content_type = "text/html"
    else:
        headers = {**SECURITY_HEADERS, "Content-Type": content_type}
        if relative.startswith("reading/assets/v2.2.4/"):
            # Only versioned, public activity resources can be reused offline/in later sessions.
            headers["Cache-Control"] = "public, max-age=86400"
        else:
            headers["Cache-Control"] = "public, max-age=3600" if request.query.get('v') else "public, no-cache"
        resource = web.FileResponse(target, headers=headers)
        return compress_static(request, resource) if target.suffix.lower() in COMPRESSIBLE_ASSETS else resource
    response = web.Response(body=body, content_type=content_type, zlib_executor_size=65536)
    response.headers.update(SECURITY_HEADERS)
    origin = web_voice_origin(request) if relative == 'index.html' else None
    worklet = f' {origin}/banban-pcm-worklet.js' if origin else ''
    response.headers["Content-Security-Policy"] = (
        f"default-src 'self'; script-src 'nonce-{nonce}'{worklet}; style-src 'nonce-{nonce}'; img-src 'self' data: blob:; "
        "media-src 'self' blob:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
    )
    if relative == "ideas/index.html":
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; "
            "img-src 'self' data: blob:; font-src 'self'; media-src 'self' blob:; connect-src 'self'; "
            "frame-src 'none'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
        )
    if relative == "reading/index.html":
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; "
            "img-src 'self' data:; font-src 'self' data:; media-src 'self' blob:; connect-src 'self'; "
            "frame-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; form-action 'self'"
        )
        response.headers["X-Frame-Options"] = "SAMEORIGIN"
    if relative.startswith("card-quiz/"):
        response.headers["Content-Security-Policy"] = (
            f"default-src 'self'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'nonce-{nonce}'; "
            "img-src 'self' data: blob:; font-src 'self'; media-src 'self' blob:; connect-src 'self'; "
            "worker-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'; form-action 'self'"
        )
        response.headers["X-Frame-Options"] = "SAMEORIGIN"
    return compress_static(request, response)
