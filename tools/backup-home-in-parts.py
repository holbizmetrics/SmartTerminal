#!/usr/bin/env python3
"""Back up SmartTerminal's home folder over a connection that keeps dropping.

tools/install-keeping-home.sh copies the home folder in ONE stream; on 2026-12-29 wireless
debugging switched itself off twice in the middle. This copies small batches, keeps every
file that arrived whole, reconnects by itself (the phone announces its new port), and at the
end writes one ordinary tar, checked against a fresh listing of the phone.

    backup-home-in-parts.py BACKUP_DIR [earlier-incomplete.tar or parts-folder ...]

A file counts as saved only if its size, change time AND sha256 match the phone. The sha256 is
there because size and time alone accepted damaged files: adb on Windows turns every line
break of `adb shell` output into two characters (found 2026-12-29; undone in repair_newlines).
Exit 0 = complete, 3 = not complete. Never writes to the phone.
Settings: ADB_CMD (json list), BATCH_BYTES, WAIT_SECONDS, RESTART_ADB=1.
"""
import hashlib, json, os, re, subprocess, sys, tarfile, time

PACKAGE = "com.holger.smartterminal"
ADB = json.loads(os.environ.get("ADB_CMD", '["adb"]'))
BATCH_BYTES = int(os.environ.get("BATCH_BYTES", 24_000_000))
BATCH_NAMES = 60_000          # bytes of names per batch, so the phone's xargs starts tar only once
WAIT_SECONDS = int(os.environ.get("WAIT_SECONDS", 1500))
RESTART_ADB = os.environ.get("RESTART_ADB") == "1"   # off by default: it cuts other adb users off
END_MARK = "##LISTING-COMPLETE##"
# `find | xargs` ends with the status of xargs, so a folder find could not read went missing without
# a word and the backup called itself complete (Linux session's attack, 2026-12-29). When find fails
# it now also hands xargs a file that does not exist, and the whole command fails. No `pipefail`:
# not every phone's sh has it.
FIND_FAILED = "/a-folder-could-not-be-read"


def find_all(what):
    return f"IFS= read -r top; {{ find \"$top\" {what} -print0 || printf \"{FIND_FAILED}\\0\"; }}"


def repair_newlines(raw):
    """Exact inverse of the Windows adb translation (it puts a CR before EVERY LF)."""
    return raw.replace(b"\r\n", b"\n")


def say(text):
    print(time.strftime("%H:%M:%S ") + text, flush=True)


class Phone:
    """Owns the connection. Rule: a command's output counts only if the command says it finished."""

    def __init__(self):
        self.serial = None
        self.last_error = ""
        self.translates = None   # does this adb rewrite line breaks? measured, not assumed

    def _adb(self, *arguments, timeout=15):
        try:
            done = subprocess.run(ADB + list(arguments), capture_output=True, timeout=timeout)
            return done.stdout.decode("utf-8", "replace")
        except subprocess.TimeoutExpired:
            return ""

    def connect(self):
        """Wait until the phone is there; False once WAIT_SECONDS have passed."""
        deadline, told, restarted = time.time() + WAIT_SECONDS, False, time.time()
        while time.time() < deadline:
            if self.serial and self._adb("-s", self.serial, "get-state").strip() == "device":
                return True
            found = re.search(r"_adb-tls-connect\S*\s+(\d+\.\d+\.\d+\.\d+:\d+)", self._adb("mdns", "services"))
            if found:
                if self.serial and self.serial != found.group(1):
                    self._adb("disconnect", self.serial)
                self.serial = found.group(1)
                self._adb("connect", self.serial)
                if self._adb("-s", self.serial, "get-state").strip() == "device":
                    say(f"connected to {self.serial}")
                    return True
            if not told:
                say("WAITING: the phone is not reachable; turn wireless debugging on again")
                told = True
            if RESTART_ADB and time.time() - restarted > 30:
                # 2026-12-29: the phone was announcing itself, but the PC's adb no longer saw it
                self._adb("kill-server"); self._adb("start-server", timeout=30)
                restarted = time.time()
            time.sleep(2)
        return False

    def measure_translation(self):
        while self.translates is None and self.connect():
            answer = self.run("printf \"a\\nb\"")[1]
            if answer in (b"a\nb", b"a\r\nb"):
                self.translates = answer == b"a\r\nb"
                say(f"this adb rewrites line breaks: {self.translates}")
            else:
                time.sleep(1)
        return self.translates is not None

    def fetch(self, command, stdin, part):
        """Run a command and keep its exact bytes in `part`, also when the connection broke."""
        raw_file = part + ".raw"
        with open(raw_file, "wb") as output:
            self.run(command, stdin, output)
        with open(raw_file, "rb") as source, open(part, "wb") as target:
            raw = source.read()
            target.write(repair_newlines(raw) if self.translates else raw)
        os.remove(raw_file)

    def run(self, command, stdin=b"", output=None, timeout=300):
        """Run inside the app's folder. Returns (finished, stdout bytes or None when written to output)."""
        line = f"run-as {PACKAGE} sh -c '{command}'"
        try:
            done = subprocess.run(ADB + ["-s", self.serial, "shell", "-T", line], input=stdin,
                                  stdout=output or subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
            self.last_error = done.stderr.decode("utf-8", "replace").strip()[-200:]
            return done.returncode == 0, done.stdout
        except subprocess.TimeoutExpired:
            self.last_error = "timed out"
            return False, None


def ask(phone, command, stdin=b""):
    refused = 0
    while refused < 4 and phone.connect():
        finished, raw = phone.run(command + f" && echo \"{END_MARK}\"", stdin)
        text = (raw or b"").decode("utf-8", "surrogateescape").replace("\r\n", "\n")
        if finished and text.endswith(END_MARK + "\n"):
            return text[: -len(END_MARK) - 1]
        # A command the phone cannot run must not be repeated forever without a word.
        refused += 1
        say(f"listing failed ({refused} of 4): {phone.last_error or 'no reason given'}")
        time.sleep(1)
    return None


def top_folders(paths):
    return sorted({"/".join(path.split("/")[:3]) for path in paths})


def list_phone(phone):
    """{path: (kind, size, mtime, mode)}, one top folder at a time so a drop costs little. None = gave up."""
    tops = ask(phone, "find files/home -mindepth 1 -maxdepth 1 -print0")
    if tops is None:
        return None
    listing, unsupported, broken_names = {}, 0, []
    form = "xargs -0 stat -c \"%s|%Y|%a|%F|%n\""
    names = [name for name in tops.split("\0") if name]
    for number, top in enumerate(names, 1):
        if number % 20 == 0:
            say(f"listing: folder {number} of {len(names)}, {len(listing)} entries so far")
        # the name goes in as data, never as part of the command
        # (`read`, because the phone's xargs has no -I; found on the real phone, 2026-12-29)
        text = ask(phone, f"{find_all('')} | {form}", top.encode("utf-8", "surrogateescape") + b"\n")
        if text is None:
            return None
        previous = top
        for line in text.split("\n")[:-1]:
            fields = line.split("|", 4)
            if len(fields) != 5 or not fields[0].isdigit():
                broken_names.append(previous)      # this line is the rest of the name before it
                continue
            previous = fields[4]
            size, mtime, mode, kind, path = fields
            kind = "file" if kind.startswith("regular") else {"directory": "dir", "symbolic link": "link"}.get(kind)
            if kind is None:
                unsupported += 1    # sockets and pipes cannot be backed up
                continue
            listing[path.rstrip("/")] = (kind, int(size), int(mtime), int(mode, 8))
    if unsupported:
        say(f"note: {unsupported} sockets or pipes cannot be backed up")
    if broken_names:
        for path in sorted(set(broken_names)):
            say(f"a name with a line break in it, starting with: {path}")
        say("Rename it on the phone, then start again. Such a name cannot be checked, so nothing is called complete.")
        return None
    return listing


class Store:
    """Owns the parts on this PC. Rule: only entries whose bytes arrived completely are known."""

    def __init__(self):
        self.entries = {}        # path -> [(part, member, source member)]
        self.damaged = set()     # (part, offset) whose contents were not the phone's

    def add(self, part):
        length, count, by_name = os.path.getsize(part), 0, {}
        try:
            # ignore_zeros: the phone's xargs starts tar many times, so a part is a chain of
            # archives. Reading only the first one copied 1.1 GB twice (2026-12-29).
            with tarfile.open(part, "r:", errors="surrogateescape", ignore_zeros=True) as archive:
                for member in archive:
                    if member.offset_data + (member.size if member.isreg() else 0) > length:
                        break
                    source = by_name.get(member.linkname) if member.islnk() else member
                    if source is None:
                        continue
                    by_name[member.name] = source
                    self.entries.setdefault(member.name.rstrip("/"), []).append((part, member, source))
                    count += 1
        except (tarfile.ReadError, EOFError):
            pass                 # cut off: everything before the cut is still good
        return count

    def find(self, path, wanted):
        kind, size, mtime, _mode = wanted
        for part, member, source in reversed(self.entries.get(path, [])):
            if int(member.mtime) != mtime or (part, source.offset_data) in self.damaged:
                continue
            if kind == "file" and source.isreg() and source.size == size:
                return part, member, source
            # not by length: this phone reports links 3 characters too long; targets are compared later
            if kind == "link" and source.issym():
                return part, member, source
        return None

    def sha256(self, found):
        part, _member, source = found
        with open(part, "rb") as handle:
            handle.seek(source.offset_data)
            digest, left = hashlib.sha256(), source.size
            while left > 0:
                block = handle.read(min(left, 1 << 20))
                if not block:
                    break
                digest.update(block); left -= len(block)
        return digest.hexdigest()


def phone_hashes(phone, listing, known):
    """sha256 of every file as the phone computes it; `known` keeps what was already asked for."""
    links = [p for p, w in listing.items() if w[0] == "link" and (p, w) not in known]
    for top in top_folders(links):
        text = ask(phone, "IFS= read -r top; find \"$top\" -type l -print -exec readlink {} \\;",
                   top.encode("utf-8", "surrogateescape") + b"\n")
        if text is None:
            return False
        lines = text.splitlines()
        for path, target in zip(lines[::2], lines[1::2]):
            if path in listing:
                known[(path, listing[path])] = target
    unknown = [p for p, w in listing.items() if w[0] == "file" and (p, w) not in known]
    for top in top_folders(unknown):
        text = ask(phone, find_all("-type f") + " | xargs -0 sha256sum",
                   top.encode("utf-8", "surrogateescape") + b"\n")
        if text is None:
            return False
        for line in text.splitlines():
            digest, path = line[:64], line[66:]      # "<64 hex><space><space or *><path>"
            if path in listing:
                known[(path, listing[path])] = digest
    return True


def wrong_contents(listing, store, known):
    """Paths whose copy differs from the phone; those copies are never used again."""
    wrong = []
    for path, wanted in listing.items():
        if wanted[0] == "dir":
            continue
        found = store.find(path, wanted)
        ours = found and (found[2].linkname if wanted[0] == "link" else store.sha256(found))
        if found is None or ours != known.get((path, wanted)):
            wrong.append(path)
            if found:
                store.damaged.add((found[0], found[2].offset_data))
    return wrong


def missing(listing, store):
    return [p for p, wanted in listing.items() if wanted[0] != "dir" and not store.find(p, wanted)]


def batches(paths, listing):
    batch, size, names = [], 0, 0
    for path in paths:
        length = len(path.encode("utf-8", "surrogateescape")) + 1
        if batch and (size + listing[path][1] > BATCH_BYTES or names + length > BATCH_NAMES):
            yield batch
            batch, size, names = [], 0, 0
        batch.append(path); size += listing[path][1]; names += length
    if batch:
        yield batch


def write_final(target, listing, store):
    opened = {}
    with tarfile.open(target, "w", format=tarfile.GNU_FORMAT, errors="surrogateescape") as out:
        for path in sorted(listing):
            kind, _size, mtime, mode = listing[path]
            entry = tarfile.TarInfo(path); entry.mtime, entry.mode = mtime, mode
            if kind == "dir":
                entry.type = tarfile.DIRTYPE
                out.addfile(entry)
                continue
            part, _member, source = store.find(path, listing[path])
            if kind == "link":
                entry.type, entry.linkname = tarfile.SYMTYPE, source.linkname
                out.addfile(entry)
                continue
            if part not in opened:
                opened[part] = open(part, "rb")
            opened[part].seek(source.offset_data); entry.size = source.size
            out.addfile(entry, opened[part])
    for handle in opened.values():
        handle.close()


def main():
    folder, earlier = sys.argv[1], sys.argv[2:]
    stamp = time.strftime("%Y%m%d-%H%M%S")
    parts_folder = os.path.join(folder, f"parts-{stamp}"); os.makedirs(parts_folder)
    phone, store, number, known = Phone(), Store(), 0, {}
    for part in earlier:
        if os.path.isdir(part):      # the parts folder of a run that was stopped
            pieces = [os.path.join(part, name) for name in sorted(os.listdir(part))]
            say(f"reusing {sum(store.add(piece) for piece in pieces)} complete entries from {len(pieces)} pieces")
            continue
        say(f"reusing {store.add(part)} complete entries from {os.path.basename(part)}")
    if not phone.measure_translation():
        say("STOP: the phone was not reachable. Nothing was copied.")
        return 3
    for _round in range(8):
        listing = list_phone(phone)
        if listing is None:
            break
        todo = missing(listing, store)
        total = sum(listing[p][1] for p in todo)
        say(f"on the phone: {len(listing)} entries; still to copy: {len(todo)} ({total/1e6:.0f} MB)")
        if not todo and listing:
            say("everything is here; now comparing the contents (sha256) with the phone")
            if not phone_hashes(phone, listing, known):
                break
            todo = wrong_contents(listing, store, known)
            say(f"contents: {len(todo)} files differ or could not be compared")
        if not todo:
            target = os.path.join(folder, f"home-{stamp}.tar")
            write_final(target, listing, store)
            check = Store(); check.add(target)
            bad = missing(listing, check) + wrong_contents(listing, check, known)
            files = sum(1 for w in listing.values() if w[0] == "file")
            say(f"RECORD: backup-in-parts entries={len(listing)} files={files} "
                f"missing_or_different={len(bad)} compared=sha256 file={target}")
            return 0 if listing and not bad else 3
        stuck = 0
        while todo and stuck < 5:
            before = len(todo)
            for batch in batches(todo, listing):
                if not phone.connect():
                    todo = None
                    break
                number += 1
                part = os.path.join(parts_folder, f"part-{number:04d}.tar")
                phone.fetch("xargs -0 tar -cf -", b"".join(p.encode("utf-8", "surrogateescape") + b"\0" for p in batch), part)
                store.add(part)
                if number % 5 == 0:
                    say(f"part {number}, {len(missing(listing, store))} entries to go")
            if todo is None:
                break
            todo = missing(listing, store)
            stuck = stuck + 1 if len(todo) == before else 0
        if todo is None:
            break
    say(f"STOP: not complete. What arrived is kept in {parts_folder}")
    return 3


if __name__ == "__main__":
    sys.exit(main())
