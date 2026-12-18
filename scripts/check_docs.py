"""Check repository-relative Markdown links and heading anchors without network access."""
from pathlib import Path
import posixpath
import re
import subprocess
from urllib.parse import unquote, urlsplit

ROOT = Path(__file__).resolve().parents[1]
LINK = re.compile(r'\]\((?:<([^>]+)>|([^\s)]+))(?:\s+"[^"]*")?\)')
HEADING = re.compile(r'^#{1,6}\s+(.+?)\s*$')


def prose(text):
    fence = ''
    for number, line in enumerate(text.splitlines(), 1):
        marker = re.match(r'^ {0,3}(\x60{3,}|~{3,})', line)
        if marker:
            if not fence:
                fence = marker[1]
            elif marker[1].startswith(fence):
                fence = ''
        elif not fence:
            yield number, line


def anchors(lines):
    result = set()
    for _, line in lines:
        heading = HEADING.match(line)
        if not heading:
            continue
        title = re.sub(r'\[([^]]+)\]\([^)]+\)', r'\1', heading[1])
        slug = re.sub(r'[^\w -]', '', title.lower()).replace(' ', '-')
        name, index = slug, 0
        while name in result:
            index += 1
            name = f'{slug}-{index}'
        result.add(name)
    return result


def main():
    names = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
    files = {name for name in names if name and (ROOT / name).is_file()}
    paths = files | {str(p).replace('\\', '/') for name in files for p in Path(name).parents}
    docs = {name: list(prose((ROOT / name).read_text('utf-8-sig')))
            for name in files if name.lower().endswith('.md')}
    headings = {name: anchors(lines) for name, lines in docs.items()}
    links = fragments = errors = 0
    for source, lines in sorted(docs.items()):
        for number, line in lines:
            for match in LINK.finditer(re.sub(r'\x60[^\x60]*\x60', '', line)):
                raw = match[1] or match[2]
                url = urlsplit(raw)
                if url.scheme or url.netloc:
                    continue
                links += 1
                target = posixpath.normpath(posixpath.join(posixpath.dirname(source), unquote(url.path))) if url.path else source
                if target not in paths:
                    problem = 'missing path'
                elif url.fragment and target in headings:
                    fragments += 1
                    if unquote(url.fragment) in headings[target]:
                        continue
                    problem = 'missing heading'
                else:
                    continue
                print(f'{source}:{number}: {problem}: {raw}')
                errors += 1
    print(f'{len(docs)} documents, {links} local links, {fragments} heading links, {errors} errors')
    return int(errors > 0)


if __name__ == '__main__':
    raise SystemExit(main())
