"""Download and verify the optional teacher web speech recognizer assets."""
import argparse
import hashlib
import shutil
import tempfile
from pathlib import Path
from urllib.request import urlopen

SOURCE = ('https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-zh-14M-2023-02-23'
          '/resolve/204ad334e2e683fd295359930cc16fc0432a23ac/')
ASSETS = {
    'encoder-epoch-99-avg-1.int8.onnx': '1c556ea57cec304e55ec4b72e52c1cc098bb01476ed7d90f3de939fe126487b1',
    'decoder-epoch-99-avg-1.int8.onnx': '22f123bb8cba9b38974b3df18a3f45e7081f4985ebb2e075d9f21f618c468bbf',
    'joiner-epoch-99-avg-1.int8.onnx': 'a7cf9d82757bdcf786059454495a9ca95e4bd7347f72473fc08d794475c36169',
    'tokens.txt': '8b294db9045d6e5f94647f4c1eec1af4da143a75053c399611444b378ff966ac',
}


def digest(path):
    sha = hashlib.sha256()
    with path.open('rb') as source:
        for chunk in iter(lambda: source.read(256 * 1024), b''):
            sha.update(chunk)
    return sha.hexdigest()


def prepare(directory):
    directory.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=directory) as staging:
        for name, expected in ASSETS.items():
            target = directory / name
            if target.is_file() and digest(target) == expected:
                continue
            downloaded = Path(staging) / name
            with urlopen(SOURCE + name, timeout=45) as source, downloaded.open('wb') as destination:
                shutil.copyfileobj(source, destination)
            if digest(downloaded) != expected:
                raise ValueError(f'Web ASR checksum mismatch: {name}')
            downloaded.replace(target)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    prepare(parser.parse_args().directory.resolve())
