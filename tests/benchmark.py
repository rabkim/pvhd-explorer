"""Reproducible warm-cache TAR microbenchmark with content checks."""
from pathlib import Path
import statistics
import subprocess
import tarfile
import tempfile

from fixtures import image
from test_reader import CMD


def run(many):
    size = 32 if many else 64
    count = 4096 if many else 1
    name = "demo/test%04d.txt" if many else "demo/pattern.bin"
    expected = {name%i if many else name for i in range(count)}
    rates = []
    with tempfile.TemporaryDirectory() as t:
        path = Path(t)
        img = image(path/"source", parts=11, block=524288, big=size<<20, many=many)
        for rep in range(3):
            with tempfile.TemporaryDirectory(dir=t) as dest:
                result = subprocess.run(CMD+["--tar",str(img),"1","/home/demo",dest],
                                        encoding="utf-8", capture_output=True, timeout=90)
                if result.returncode:
                    raise RuntimeError(result.stderr)
                lines = result.stdout.splitlines()
                print(lines[1])
                values = dict(x.split("=") for x in lines[1].split())
                assert int(values["bytes"]) == size<<20
                rates.append(float(values["MiB/s"]))
                names = set()
                with tarfile.open(Path(lines[0])/"Files.tar") as archive:
                    for m in archive:
                        if m.isfile():
                            assert m.size == (size<<20)//count
                            with archive.extractfile(m) as f:
                                while buf := f.read(65536):
                                    assert buf == bytes(range(32))*(len(buf)//32)
                            names.add(m.name)
                assert names == expected
        print(f"{count} file(s), {size} MiB. Median {statistics.median(rates):.2f} MiB/s")


if __name__ == "__main__":
    run(False)
    run(True)
