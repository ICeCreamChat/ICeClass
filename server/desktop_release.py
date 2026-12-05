"""Public desktop shell updates; no teacher credentials or classroom binding required."""
from __future__ import annotations

from pathlib import Path
from update_payloads import PayloadResponse, install_update_payloads


def install_desktop_updates(app, root: Path, *, reply, parse_version):
    payloads = install_update_payloads(app, root, executable='ICeClass.Desktop.exe', prefix='/api/desktop/update',
                                       reply=reply, parse_version=parse_version, legacy_max_size=180 * 1024 * 1024)

    async def check(request):
        current = parse_version(request.query.get('currentVersion', ''))
        if current is None:
            return reply({'error': '当前版本号格式不正确。'}, 400)
        release = await payloads.load_executable()
        if release is None:
            return reply({'available': False})
        data, _ = release
        if parse_version(data['version']) <= current:
            return reply({'available': False, 'version': data['version']})
        return reply({'available': True, **data, 'downloadUrl': '/api/desktop/update/download'})

    async def download(request):
        release = await payloads.load_executable()
        if release is None:
            return reply({'error': '学校暂未发布桌面端更新。'}, 404)
        _, executable = release
        return PayloadResponse(executable, headers={
            'Content-Type': 'application/octet-stream',
            'Content-Disposition': 'attachment; filename="ICeClass.Desktop.exe"',
            'Cache-Control': 'no-store',
            'X-Content-Type-Options': 'nosniff',
        })

    app.router.add_get('/api/desktop/update', check)
    app.router.add_get('/api/desktop/update/download', download)
