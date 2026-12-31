"""Prepare the pinned rc.2 UCRT64 OCR directory for build.ps1 -OcrDirectory."""
import argparse
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import urllib.request
import zipfile

SOURCE_SHA = '350089fed3c895a1998c64c1bbd3569711998e60c7db930bf73e59f8ffdaaa07'


def digest(path):
    result = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


def unpack(path):
    # Node 24 supplies zstd on platforms where Python lacks that codec.
    script = """process.stdout.write(require('node:zlib').zstdDecompressSync(
        require('node:fs').readFileSync(process.argv[1]),{maxOutputLength:268435456}))"""
    return tarfile.open(fileobj=io.BytesIO(subprocess.check_output(['node', '-e', script, str(path)])))


def prepare(sources, output, cache, offline):
    if output.exists():
        raise FileExistsError(output)
    if digest(sources) != SOURCE_SHA:
        raise ValueError('Unexpected OCR source archive. Use the rc.2 release.')
    output.parent.mkdir(parents=True, exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(sources) as src, tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        stage = Path(tmp) / 'ocr'
        stage.mkdir()
        manifest = json.loads(src.read('BUILD-MANIFEST.json'))
        remaining = json.loads(src.read('origins.json'))
        for key, entry in manifest['packages'].items():
            url = entry['url']
            path = cache / url.rsplit('/', 1)[1]
            if not path.exists() and not offline:
                data = urllib.request.urlopen(url, timeout=90)
                with data:
                    raw = data.read(64 * 1024 * 1024)
                if hashlib.sha256(raw).hexdigest() != entry['sha256']:
                    raise ValueError(url)
                path.write_bytes(raw)
            if digest(path) != entry['sha256']:
                raise ValueError(path)
            with unpack(path) as archive:
                for name, metadata in list(remaining.items()):
                    if metadata['package'] != key:
                        continue
                    member = archive.getmember('ucrt64/bin/' + name)
                    if not member.isfile():
                        raise ValueError(name)
                    binary = archive.extractfile(member).read()
                    if hashlib.sha256(binary).hexdigest() != metadata['sha256']:
                        raise ValueError(name)
                    (stage / name).write_bytes(binary)
                    del remaining[name]
        if remaining:
            raise ValueError(sorted(remaining))
        for name in src.namelist():
            if name.startswith(('tessdata/', 'licenses/')) or name in (
                    'BUILD-MANIFEST.json', 'THIRD-PARTY.txt', 'GPL-3.0.txt'):
                target = stage / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(src.read(name))
        stage.rename(output)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('sources', type=Path)
    parser.add_argument('--output', type=Path, default=Path('windows/build/ocr'))
    parser.add_argument('--cache', type=Path, default=Path('windows/build/packages'))
    parser.add_argument('--offline', action='store_true')
    prepare(**vars(parser.parse_args()))
