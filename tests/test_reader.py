"""Run with Python 3.10+ and a built application. No installed Python packages needed."""
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest

from fixtures import binary, image

ROOT = Path(__file__).resolve().parents[1]
APP = Path(os.environ.get("PVHD_APP", ROOT / "dist" / "PvhdExplorer.exe")).resolve()
CMD = ["dotnet", str(APP)] if APP.suffix == ".dll" else [str(APP)]


def digest(root):
    return {f.name: hashlib.sha256(f.read_bytes()).digest() for f in root.iterdir() if f.is_file()}


class ReaderTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.src, self.dst = self.root / "source", self.root / "output"
        self.dst.mkdir()

    def cli(self, *args, fail=False):
        result = subprocess.run(CMD + list(map(str, args)), text=True, encoding="utf-8",
                                capture_output=True, timeout=45)
        if fail:
            self.assertEqual(result.returncode, 1, result.stdout)
            return result.stderr
        self.assertEqual(result.returncode, 0, result.stderr)
        return result.stdout

    def export(self, mode, img, n=1, path="/home/demo"):
        data = self.cli(mode, img, n, path, self.dst)
        return Path(data.splitlines()[0])

    def check_archive(self, img, bs):
        out = self.export("--tar", img)
        self.assertFalse((out / "INCOMPLETE.txt").exists())
        with tarfile.open(out / "Files.tar") as t:
            self.assertEqual(t.extractfile("demo/File/note.txt").read(), b"child")
            self.assertEqual(t.extractfile("demo/file").read(), b"short file")
            # Equal inode numbers can be visited in either order.
            pair = [t.getmember(name) for name in ("demo/file", "demo/link")]
            regular, link = sorted(pair, key=lambda member: member.islnk())
            self.assertTrue(regular.isfile())
            self.assertTrue(link.islnk())
            self.assertEqual(link.linkname, regular.name)
            self.assertEqual(t.extractfile("demo/link").read(), b"short file")
            self.assertEqual(t.extractfile("demo/данные.txt").read(), binary())
            self.assertEqual(t.extractfile("demo/.hidden").read(), b"config")
            self.assertEqual(t.extractfile("demo/hole").read(), bytes(bs)+b"tail")
            self.assertEqual(t.getmember("demo/empty").size, 0)
            self.assertNotIn("demo/skip", t.getnames())

    def test_gpt_multiple_volumes_and_read_only(self):
        img = image(self.src, parts=4)
        before = digest(self.src)
        layout = self.cli("--list", self.src / "Backup.pfi")
        self.assertIn("TestRoot", layout)
        self.assertIn("FAT32", layout)
        self.check_archive(img, 4096)
        out = self.export("--copy", self.src / "Backup.pfi", 2, "/README.TXT")
        self.assertEqual((out / "Files" / "README.TXT").read_bytes(), b"Hello!")
        self.assertEqual(before, digest(self.src))

    def test_mbr_single_part_small_blocks(self):
        self.check_archive(image(self.src, scheme="mbr", parts=1, bs=1024, wide=False, block=65536), 1024)

    def test_unpartitioned_ext4(self):
        self.check_archive(image(self.src, scheme="bare", parts=1, bs=2048, stem="drive-b"), 2048)

    def test_large_sectors(self):
        self.check_archive(image(self.src, sector=4096, parts=2, block=524288), 4096)

    def test_split_lz4_matches_and_read_coalescing(self):
        img = image(self.src, parts=5, block=524288, big=8<<20)
        result = self.cli("--tar", img, 1, "/home/demo", self.dst)
        out = Path(result.splitlines()[0])
        stats = dict(x.split("=") for x in result.splitlines()[1].split())
        self.assertLess(int(stats["reads"]), int(stats["blocks"]))
        with tarfile.open(out / "Files.tar") as f:
            self.assertEqual(f.extractfile("demo/pattern.bin").read(), bytes(range(32))*(8<<15))

    def test_folders_are_unique_and_case_safe(self):
        img = image(self.src)
        for _ in range(2):
            out = self.export("--copy", img)
            d = out / "Files" / "demo"
            self.assertEqual((d/"File"/"note.txt").read_bytes(), b"child")
            self.assertEqual((d/"данные.txt").read_bytes(), binary())
            self.assertTrue(any(f.is_file() and f.name.startswith("file") and
                                f.read_bytes()==b"short file" for f in d.iterdir()))
        self.assertEqual(len(list(self.dst.iterdir())), 2)

    def test_truncated_part(self):
        img = image(self.src)
        f = self.src / "storage_e00.p01"
        f.write_bytes(f.read_bytes()[:-512])
        self.assertIn("length", self.cli("--list", img, fail=True))

    def test_missing_part(self):
        img = image(self.src)
        (self.src / "storage_e00.p02").unlink()
        self.assertIn(".p02", self.cli("--list", img, fail=True))

    def test_wrong_data_crc_keeps_incomplete_marker(self):
        img = image(self.src, parts=1, big=8<<20)
        f = self.src / "storage_e00.pbe"
        data = bytearray(f.read_bytes())
        pos = data.find(b"Pbd:", 4096)
        for _ in range(4):
            pos = data.find(b"Pbd:", pos+4)
        self.assertGreater(pos, 0)
        data[pos+102] ^= 1
        f.write_bytes(data)
        self.assertIn("CRC", self.cli("--tar", img, 1, "/home/demo", self.dst, fail=True))
        self.assertEqual(len(list(self.dst.glob("*/INCOMPLETE.txt"))), 1)

    def test_index_crc(self):
        img = image(self.src)
        b = bytearray(img.read_bytes())
        b[0x5200] ^= 1
        img.write_bytes(b)
        self.assertIn("CRC", self.cli("--list", img, fail=True))

    def test_pfi_folder_with_multiple_images(self):
        img = image(self.src)
        (self.src / "other.pvhd").write_bytes(b"other")
        self.assertIn("TestRoot", self.cli("--list", self.src / "Backup.pfi"))
        self.assertIn("single", self.cli("--list", self.src, fail=True))

    def test_refuse_source_as_output(self):
        img = image(self.src)
        self.assertIn("destination", self.cli("--copy", img, 1, "/home", self.src, fail=True))


if __name__ == "__main__":
    unittest.main(verbosity=2)
