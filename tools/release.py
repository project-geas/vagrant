#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-only
"""Own the desktop release build, isolated export, package audit and player archive."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import shutil
import sys
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
import zipfile


class DesktopRelease:
    VERSION = "4.7.2"
    TARGETS = {
        "linux-x64": ("Linux x86_64", "linux", "x86_64", "ProjectVagrant.x86_64"),
        "windows-x64": ("Windows x86_64", "windows", "x86_64", "ProjectVagrant.exe"),
        "macos-universal": ("macOS Universal", "macos", "universal", "Project Vagrant.app"),
        "android-arm64": ("Android arm64", "android", "arm64", "ProjectVagrant.apk"),
        "ios-arm64": ("iOS arm64", "ios", "arm64", "Project Vagrant.ipa"),
    }
    #: The hosts each target may be built on. Android cross-compiles from Linux or macOS;
    #: iOS needs Xcode, and so macOS.
    HOSTS = {
        "linux-x64": {"Linux"}, "windows-x64": {"Windows"}, "macos-universal": {"Darwin"},
        "android-arm64": {"Linux", "Darwin"}, "ios-arm64": {"Darwin"},
    }
    #: The suffix the engine's native library carries on each platform.
    NATIVE_SUFFIX = {"linux": "so", "windows": "dll", "macos": "dylib", "android": "so", "ios": "dylib"}
    #: The targets whose player is an application this host can run and check.
    RUNNABLE = {"linux-x64", "windows-x64", "macos-universal"}
    #: The engine's native library for each host, which the editor loads while it exports.
    HOST_NATIVE = {"Linux": ("linux", "x86_64", "so"), "Windows": ("windows", "x86_64", "dll"),
                   "Darwin": ("macos", "universal", "dylib")}

    def __init__(self, args):
        self.args = args
        self.root = Path(__file__).resolve().parents[1]
        self.engine = self.root / "addons/wol_engine"
        self.cache = Path.home() / ".cache/vagrant-release-tools" / self.VERSION
        self.cache.mkdir(parents=True, exist_ok=True)
        self.preset, self.native_platform, self.arch, self.executable = self.TARGETS[args.target or "linux-x64"]
        #: The packages the ahead-of-time compiler used, for the iOS player's own notices.
        self.aot_packages = {}

    def run(self, *command, cwd=None):
        print("+", " ".join(map(str, command)), flush=True)
        subprocess.run(list(map(str, command)), cwd=cwd or self.root, check=True)

    def package_directory(self, name, number):
        """Where a package was unpacked: the NuGet cache, or the SDK's own packs.

        A runtime pack that the installed workload carries lives in the SDK's packs folder,
        where the restore finds it and never copies it into the NuGet cache.
        """
        cache = os.environ.get("NUGET_PACKAGES")
        nuget = Path(cache) if cache else Path.home() / ".nuget" / "packages"
        candidates = [nuget / name.lower() / number]
        roots = []
        if os.environ.get("DOTNET_ROOT"):
            roots.append(Path(os.environ["DOTNET_ROOT"]))
        dotnet = shutil.which("dotnet")
        if dotnet:
            roots.append(Path(dotnet).resolve().parent)
        for root in roots:
            candidates.append(root / "packs" / name / number)
        for candidate in candidates:
            if candidate.is_dir():
                return candidate
        return candidates[0]

    def preflight(self, *, managed=False, source=False):
        """Check build inputs before downloads, exports or output-directory creation."""
        errors = []
        host = platform.system()
        target = {"Linux": "linux-x64", "Windows": "windows-x64", "Darwin": "macos-universal"}.get(host)
        if self.args.target != target and host not in self.HOSTS[self.args.target]:
            errors.append(f"Build {self.args.target} on its native host (this host is {host}).")
        if sys.version_info < (3, 12):
            errors.append("Install Python 3.12 or newer.")
        if managed:
            requested = json.loads((self.root / "global.json").read_text())["sdk"]["version"]
            dotnet = shutil.which("dotnet")
            if not dotnet:
                errors.append(f"Install .NET SDK {requested} and put dotnet on PATH (required by global.json).")
            else:
                # Let the SDK resolver enforce global.json, including its roll-forward policy.
                result = subprocess.run([dotnet, "--version"], cwd=self.root, capture_output=True, text=True)
                if result.returncode:
                    installed = subprocess.run([dotnet, "--list-sdks"], cwd=self.root, capture_output=True, text=True)
                    versions = ", ".join(line.split()[0] for line in installed.stdout.splitlines() if line.strip()) or "none"
                    errors.append(f"Install .NET SDK {requested}, as required by global.json. Installed SDKs: {versions}.")
            if self.args.target == "android-arm64" and dotnet:
                # The Android export publishes the game as an Android application, which needs the
                # Android workload and a Java toolchain beside the SDK.
                workloads = subprocess.run([dotnet, "workload", "list"], cwd=self.root, capture_output=True, text=True)
                if "android" not in workloads.stdout:
                    errors.append("Install the .NET Android workload: dotnet workload install android.")
                if not os.environ.get("ANDROID_HOME") and not os.environ.get("ANDROID_SDK_ROOT"):
                    errors.append("Set ANDROID_HOME to an Android SDK with the platform and build tools installed.")
                if not shutil.which("java"):
                    errors.append("Install a Java 17 toolchain and put java on PATH for the Android build.")
                if not self.args.keystore or not Path(self.args.keystore).is_file():
                    errors.append("Set the Android signing key with --keystore, --keystore-user and --keystore-password.")
                elif not self.args.keystore_password or not self.args.keystore_user:
                    errors.append("Give the Android signing key's alias and password with --keystore-user and --keystore-password.")
            if self.args.target == "ios-arm64":
                # The iOS player is an Apple application: Xcode builds it and Apple signs it.
                if not shutil.which("xcodebuild"):
                    errors.append("Install Xcode and put xcodebuild on PATH for the iOS build.")
                if dotnet:
                    workloads = subprocess.run([dotnet, "workload", "list"], cwd=self.root, capture_output=True, text=True)
                    if "ios" not in workloads.stdout:
                        errors.append("Install the .NET iOS workload: dotnet workload install ios.")
                if not self.args.project_only:
                    if not self.args.team_id:
                        errors.append("Set the Apple team that owns the application with --team-id.")
                    if not self.args.signing_identity:
                        errors.append("Set the Apple signing identity with --signing-identity.")
        identity = {"game_source": "archive", "game_commit": None, "game_worktree_dirty": None}
        if source and (self.root / ".git").exists():
            git = shutil.which("git")
            if not git:
                errors.append("Install Git and put it on PATH to record this checkout's revision, or build from a source ZIP.")
            else:
                revision = subprocess.run([git, "rev-parse", "--verify", "HEAD"], cwd=self.root, capture_output=True, text=True)
                status = subprocess.run([git, "status", "--porcelain", "--ignore-submodules=all"], cwd=self.root, capture_output=True, text=True)
                if revision.returncode or status.returncode:
                    errors.append("Cannot read this checkout's Git revision/status. Repair the checkout or use a source ZIP.")
                else:
                    identity = {"game_source": "git", "game_commit": revision.stdout.strip(), "game_worktree_dirty": bool(status.stdout)}
        if errors:
            raise RuntimeError("Build prerequisites are not ready:\n- " + "\n- ".join(errors))
        return identity

    def verify_projection(self):
        self.preflight(managed=True)
        editor, _ = self.prepare()
        # Editor import creates UID metadata beside scripts. Keep those writes out of the immutable SDK.
        with tempfile.TemporaryDirectory(prefix="vagrant-projection-", dir=self.cache, ignore_cleanup_errors=True) as temporary:
            stage = Path(temporary)
            for name in ("project.godot", "Vagrant.csproj", "Vagrant.sln", "global.json", "Directory.Build.props", "export_presets.cfg",
                         "EngineBootstrap.cs", "gameplay", "scenes", "tests"):
                source = self.root / name
                if source.is_dir():
                    shutil.copytree(source, stage / name, ignore=shutil.ignore_patterns("bin", "obj"))
                else:
                    shutil.copy2(source, stage / name)
            shutil.copytree(self.engine, stage / "addons/wol_engine")
            (stage / ".godot").mkdir()
            (stage / ".godot/extension_list.cfg").write_text("res://addons/wol_engine/native/spatial.gdextension\n")
            self.run("dotnet", "build", stage / "Vagrant.csproj", "--nologo")
            self.run(editor, "--headless", "--editor", "--import", "--path", stage, "--quit")
            for scene in ("actor_projection_contracts", "animation_script_contracts", "room_ordering_contracts"):
                self.run(editor, "--headless", "--path", stage, f"res://tests/{scene}.tscn",
                         "--", "--install-root=" + str(stage / "empty-installation"))

    def fetch(self, url, destination=None):
        """Fetch a URL, retrying a network that falters for a moment.

        A build that fails because a connection broke once is not a build that
        says anything about the game.
        """
        failure = None
        for attempt in range(3):
            try:
                if destination is None:
                    with urllib.request.urlopen(url) as response:
                        return response.read()
                urllib.request.urlretrieve(url, destination)
                return destination
            except (urllib.error.URLError, OSError) as error:
                failure = error
                time.sleep(2 * (attempt + 1))
        raise RuntimeError(f"Download failed: {url}") from failure

    def download(self, filename):
        base = f"https://github.com/godotengine/godot/releases/download/{self.VERSION}-stable/"
        sums = self.fetch(base + "SHA512-SUMS.txt").decode()
        expected = next(line.split()[0] for line in sums.splitlines() if line.endswith(filename))
        target = self.cache / filename
        if not target.exists():
            partial = target.with_suffix(target.suffix + ".download")
            self.fetch(base + filename, partial)
            partial.replace(target)
        with target.open("rb") as source:
            if hashlib.file_digest(source, "sha512").hexdigest() != expected:
                raise RuntimeError(f"Official checksum mismatch: {filename}")
        return target

    def unzip(self, archive, destination, strip_templates=False):
        with zipfile.ZipFile(archive) as packed:
            for entry in packed.infolist():
                path = Path(entry.filename)
                if path.is_absolute() or ".." in path.parts:
                    raise RuntimeError("Unsafe archive path: " + entry.filename)
                if entry.is_dir():
                    continue
                if strip_templates:
                    if path.parts[0] != "templates":
                        raise RuntimeError("Unexpected template archive entry")
                    path = Path(*path.parts[1:])
                output = destination / path
                output.parent.mkdir(parents=True, exist_ok=True)
                output.write_bytes(packed.read(entry))
                mode = entry.external_attr >> 16
                if mode:
                    output.chmod(mode & 0o777)

    def vendor(self):
        if self.engine.exists():
            raise RuntimeError("Move the existing addon aside before replacing the vendored release.")
        release = {"schema": 1, "godot": self.VERSION, "targets": {}}
        with tempfile.TemporaryDirectory(prefix="vagrant-vendor-", dir=self.cache, ignore_cleanup_errors=True) as temp:
            stage = Path(temp)
            for archive_name in self.args.vendor_runtime:
                archive = Path(archive_name).resolve()
                digest = hashlib.sha256(archive.read_bytes()).hexdigest()
                if archive.with_suffix(".zip.sha256").read_text().split()[0] != digest:
                    raise RuntimeError("Engine release archive checksum mismatch")
                with zipfile.ZipFile(archive) as packed:
                    manifest = json.loads(packed.read("RUNTIME.json"))
                    commit, target = manifest["commit"], manifest["target"]
                    if target not in self.TARGETS or target in release["targets"] or manifest["godot"] != self.VERSION:
                        raise RuntimeError("Each matching SDK must be provided exactly once")
                    if release.setdefault("commit", commit) != commit:
                        raise RuntimeError("Engine SDK commits do not match")
                    source_release = manifest.get("release", "https://github.com/RakuenSoftware/wol-engine-release/releases/tag/runtime-" + commit)
                    allowed_releases = {
                        "https://github.com/RakuenSoftware/" + repository + "/releases/tag/" + prefix + commit
                        for repository, prefixes in (("wol-engine", ("runtime-", "resources-")), ("wol-engine-release", ("runtime-",)))
                        for prefix in prefixes
                    }
                    if source_release not in allowed_releases:
                        raise RuntimeError("Unexpected engine release provenance")
                    if release.setdefault("release", source_release) != source_release:
                        raise RuntimeError("Engine SDK releases do not match")
                    if release.setdefault("binary_commit", manifest.get("binary_commit", commit)) != manifest.get("binary_commit", commit):
                        raise RuntimeError("Engine SDK binary revisions do not match")
                    expected = set(manifest["files"]) | {"RUNTIME.json"}
                    if {p.filename for p in packed.infolist() if not p.is_dir()} != expected:
                        raise RuntimeError("Engine release archive file list mismatch")
                    for name, checksum in manifest["files"].items():
                        path = Path(name)
                        if path.is_absolute() or ".." in path.parts:
                            raise RuntimeError("Unsafe engine release path")
                        data = packed.read(name)
                        if hashlib.sha256(data).hexdigest() != checksum:
                            raise RuntimeError("Engine release file checksum mismatch: " + name)
                        if name.startswith("editor/"):
                            continue
                        if path.suffix.lower() in (".c", ".cpp", ".cc", ".cxx", ".hpp", ".h", ".hxx", ".pdb", ".snupkg", ".csproj", ".sln", ".gd", ".gdshader", ".gdshaderinc", ".glsl", ".hlsl", ".shader", ".py", ".sh", ".ps1", ".js", ".ts", ".rs", ".map", ".log"):
                            raise RuntimeError("Implementation/development file in engine SDK: " + name)
                        if path.suffix == ".cs":
                            if data.strip():
                                raise RuntimeError("Engine implementation source is not vendored")
                            data = b"\n"
                        if path.suffix in (".txt", ".md", ".svg", ".uid", ".tscn", ".gdextension", ".props", ".json"):
                            data = data.replace(b"\r\n", b"\n")
                        if name.startswith(("managed/", "portable/", ".dependencies/")) or name in ("GodotApi.props", "WolEngine.props"):
                            destination = stage / "platforms" / target / path
                        else:
                            destination = stage / path
                        if destination.exists() and destination.read_bytes() != data:
                            raise RuntimeError("Common SDK resources differ: " + name)
                        destination.parent.mkdir(parents=True, exist_ok=True)
                        destination.write_bytes(data)
                    (stage / "platforms" / target / "RUNTIME.json").write_bytes(packed.read("RUNTIME.json").replace(b"\r\n", b"\n"))
                    release["targets"][target] = {"asset": archive.name, "sha256": digest}
            if set(release["targets"]) != set(self.TARGETS):
                raise RuntimeError("Every runtime SDK is required")
            release["files"] = {p.relative_to(stage).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                                for p in sorted(stage.rglob("*")) if p.is_file()}
            (stage / "VENDOR.json").write_text(json.dumps(release, indent=2) + "\n")
            shutil.copytree(stage, self.engine)
        print("VENDORED_ENGINE:", release["release"])

    def prepare(self):
        host = platform.system()
        self.runtime = json.loads((self.engine / "VENDOR.json").read_text())
        if self.runtime["godot"] != self.VERSION or self.args.target not in self.runtime["targets"]:
            raise RuntimeError("Vendored engine Godot version or target mismatch")
        expected = set(self.runtime["files"]) | {"VENDOR.json"}
        actual = {p.relative_to(self.engine).as_posix() for p in self.engine.rglob("*") if p.is_file()}
        if actual != expected:
            raise RuntimeError("Vendored runtime file list does not match VENDOR.json")
        for name, checksum in self.runtime["files"].items():
            if hashlib.sha256((self.engine / name).read_bytes()).hexdigest() != checksum:
                raise RuntimeError("Vendored runtime checksum mismatch: " + name)
        self.sdk = self.engine / "platforms" / self.args.target
        api = self.sdk / ".dependencies/godot-api"
        slug = {"Linux": "linux_x86_64", "Windows": "win64", "Darwin": "macos.universal"}[host]
        original = self.cache / ("official-editor-" + slug)
        if not original.exists():
            self.unzip(self.download(f"Godot_v{self.VERSION}-stable_mono_{slug}.zip"), original)
        pattern = {"Linux": "*mono_linux.x86_64", "Windows": "*mono_win64.exe", "Darwin": "Contents/MacOS/Godot"}[host]
        source_editor = next(original.rglob(pattern))
        qualified = self.cache / "qualified" / self.runtime["commit"] / self.args.target
        if host == "Darwin":
            bundle = source_editor.parents[2]
            destination = qualified / "Godot.app"
        else:
            bundle = source_editor.parent
            destination = qualified / "editor"
        if not destination.exists():
            shutil.copytree(bundle, destination)
        editor = destination / source_editor.relative_to(bundle)
        installed_api = destination / ("Contents/Resources/GodotSharp/Api" if host == "Darwin" else "GodotSharp/Api")
        for configuration in ("Debug", "Release"):
            for library in (api / "api" / configuration).glob("*.dll"):
                shutil.copy2(library, installed_api / configuration / library.name)
        if host == "Darwin":
            # Retain the official editor's own entitlements when re-signing its replaced API resources.
            entitlements = subprocess.check_output(["codesign", "-d", "--entitlements", ":-", str(bundle)])
            signing = qualified / "editor.entitlements"
            signing.write_bytes(entitlements)
            self.run("codesign", "--force", "--deep", "--sign", "-", "--options=runtime", "--entitlements", signing, destination)
            self.run("codesign", "--verify", "--deep", "--strict", destination)
        editor.chmod(editor.stat().st_mode | 0o111)
        if host == "Windows":
            templates = Path(os.environ["APPDATA"]) / "Godot/export_templates"
        elif host == "Darwin":
            templates = Path.home() / "Library/Application Support/Godot/export_templates"
        else:
            templates = Path(os.environ.get("XDG_DATA_HOME", Path.home() / ".local/share")) / "godot/export_templates"
        installed = templates / f"{self.VERSION}.stable.mono"
        if not (installed / "version.txt").is_file():
            self.unzip(self.download(f"Godot_v{self.VERSION}-stable_mono_export_templates.tpz"), installed, True)
        self.templates = installed
        (self.root / ".godot").mkdir(exist_ok=True)
        (self.root / ".godot/extension_list.cfg").write_text("res://addons/wol_engine/native/spatial.gdextension\n")
        return editor, api

    def audit(self, output):
        # Inspect loose files as well as the PCK, whose contents the exported player checks below.
        retail = json.loads((self.root / "gameplay/installation/retail_digests.json").read_text())
        retail_hashes = set(retail.values())
        retail_formats = {Path(name).suffix.lower() for name in retail} | {".str", ".xa", ".cue", ".iso", ".chd", ".img"}
        forbidden = {".cs", ".cpp", ".hpp", ".h", ".pdb", ".mdb", ".csproj", ".sln", ".cue", ".iso", ".chd", ".xml"}
        contents = {}
        for file in output.rglob("*"):
            if file.is_symlink():
                raise RuntimeError("Player packages must not depend on checkout symlinks: " + str(file))
            if file.is_file():
                contents[file.relative_to(output).as_posix()] = file.read_bytes()
        members = dict(contents)
        if self.args.target == "android-arm64":
            # A phone's player is one package. The game's own files are the assets it carries;
            # the rest of the package belongs to the platform.
            with zipfile.ZipFile(output / self.executable) as packed:
                members = {name: packed.read(name) for name in packed.namelist() if not name.endswith("/")}
            contents = {name: data for name, data in members.items() if name.startswith("assets/")}
        elif self.args.target == "ios-arm64" and self.args.project_only:
            # The unsigned export is the Xcode project itself. Its frameworks hold the engine's
            # library, and the player's own files are the package the project carries.
            contents = {name: data for name, data in members.items()
                        if name.endswith(".pck") or ".framework/" in name}
        elif self.args.target == "ios-arm64":
            # The iOS package carries the application itself. Its frameworks are the platform's
            # own code, and the player's own files are the package the application holds.
            with zipfile.ZipFile(output / self.executable) as packed:
                members = {name: packed.read(name) for name in packed.namelist() if not name.endswith("/")}
            contents = {name: data for name, data in members.items()
                        if name.startswith("Payload/") and ".framework/" not in name}
        for name, data in contents.items():
            # Godot's UID index is generated metadata, not an installed disc file.
            if name.endswith(".godot/uid_cache.bin"):
                continue
            suffix = Path(name).suffix.lower()
            if suffix == ".cs":
                # A script travels as an empty identity; the code itself is in the assembly.
                if data.strip():
                    raise RuntimeError("C# source in player: " + name)
                continue
            if suffix in forbidden:
                raise RuntimeError("Source, symbols or disc image in player: " + name)
            if suffix in retail_formats:
                raise RuntimeError("Retail disc file format in player: " + name)
            if any(p in ("disc", "cache", "captures", "screenshots", "test-results", ".git", ".dependencies") for p in Path(name).parts):
                raise RuntimeError("Private/development data in player: " + name)
        for name, data in members.items():
            signature = data[:12]
            digest = hashlib.sha256(data).hexdigest()
            if (len(data) >= 32 and digest in retail_hashes) or signature.startswith(b"PS-X EXE") or signature == b"\0" + b"\xff" * 10 + b"\0":
                raise RuntimeError("Retail disc content/signature in player: " + name)
        if self.args.target == "ios-arm64":
            # The iOS player carries no managed assembly: its code is compiled ahead of time into
            # the application's own framework. The package must hold the game's own data and the
            # engine's own library.
            if not any(member.endswith(".pck") for member in members):
                raise RuntimeError("The iOS player did not carry the game's package.")
            native = "libspatial.ios.template_release.arm64.framework"
            if self.args.project_only:
                # The unsigned export keeps the framework beside the project that links it.
                if not any(native + "/" in member for member in members):
                    raise RuntimeError("The export did not carry the engine's native library: " + native)
            elif not any("Frameworks/" + native + "/" in member for member in members):
                raise RuntimeError("The player did not carry the engine's native library: " + native)
        else:
            for name, source in (("GodotSharp.dll", ".dependencies/godot-api/api/Release/GodotSharp.dll"),
                                 ("WolEngine.dll", "managed/Release/WolEngine.dll")):
                expected = hashlib.sha256((self.sdk / source).read_bytes()).hexdigest()
                libraries = [data for member, data in contents.items() if member.endswith("/" + name) or member == name]
                if not libraries or any(hashlib.sha256(data).hexdigest() != expected for data in libraries):
                    raise RuntimeError("The player did not retain the pinned Release library: " + name)

            expected_core = hashlib.sha256((self.sdk / "portable/Release/WolEngine.Core.dll").read_bytes()).hexdigest()
            libraries = [data for member, data in contents.items() if member.endswith("/WolEngine.Core.dll") or member == "WolEngine.Core.dll"]
            if not libraries or any(hashlib.sha256(data).hexdigest() != expected_core for data in libraries):
                raise RuntimeError("The player did not retain the pinned portable core library")
            if self.args.target == "android-arm64":
                # The engine's native library travels as a native object of the application, not as a resource.
                native = f"libspatial.{self.native_platform}.template_release.{self.arch}.{self.NATIVE_SUFFIX[self.native_platform]}"
                if not any(member.endswith("/" + native) for member in members):
                    raise RuntimeError("The player did not carry the engine's native library: " + native)

    def build(self):
        output = Path(self.args.output or self.root / "dist" / self.args.target).resolve()
        if output.exists() and any(output.iterdir()):
            raise RuntimeError("Choose an empty output directory; existing files are not removed.")
        version = self.args.version
        if not version or any(c not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-" for c in version):
            raise RuntimeError("Version must contain only letters, digits, dots, hyphens or underscores.")
        identity = self.preflight(managed=True, source=True)
        editor, api = self.prepare()
        output.mkdir(parents=True, exist_ok=True)
        # A whitelist prevents local discs, caches, test assets and unrelated engine content entering the exporter.
        # The editor may still hold the stage when the export ends, and a locked directory is not a
        # failed build: the stage is a cache, and the next build makes another.
        with tempfile.TemporaryDirectory(prefix="vagrant-export-", dir=self.cache, ignore_cleanup_errors=True) as temp:
            stage = Path(temp)
            for name in ("project.godot", "Vagrant.csproj", "Vagrant.sln", "global.json", "Directory.Build.props", "export_presets.cfg", "EngineBootstrap.cs", "gameplay", "scenes"):
                source = self.root / name
                if source.is_dir():
                    shutil.copytree(source, stage / name, ignore=shutil.ignore_patterns("bin", "obj"))
                else:
                    shutil.copy2(source, stage / name)
            # The staged project builds against the target's platform, not the host's.
            props = stage / "Directory.Build.props"
            props.write_text(props.read_text().replace(
                "<Project>",
                "<Project>\n  <PropertyGroup>\n    <WolEngineTarget>" + self.args.target + "</WolEngineTarget>\n  </PropertyGroup>",
                1))
            addon = stage / "addons/wol_engine"
            shutil.copytree(self.engine / "runtime", addon / "runtime")
            sdk = addon / "platforms" / self.args.target
            sdk.mkdir(parents=True)
            shutil.copy2(self.sdk / "GodotApi.props", sdk / "GodotApi.props")
            shutil.copy2(self.sdk / "WolEngine.props", sdk / "WolEngine.props")
            shutil.copytree(self.sdk / "managed", sdk / "managed")
            shutil.copytree(self.sdk / "portable", sdk / "portable")
            (addon / "native/bin").mkdir(parents=True)
            shutil.copy2(self.engine / "native/spatial.gdextension", addon / "native/spatial.gdextension")
            suffix = self.NATIVE_SUFFIX[self.native_platform]
            binary = self.engine / f"native/bin/libspatial.{self.native_platform}.template_release.{self.arch}.{suffix}"
            shutil.copy2(binary, addon / "native/bin" / binary.name)
            # The editor loads the engine's own library while it exports, so the host's library
            # stands beside the target's. The exporter leaves the host's library out of the package.
            host_platform, host_arch, host_suffix = self.HOST_NATIVE[platform.system()]
            host_binary = self.engine / f"native/bin/libspatial.{host_platform}.template_release.{host_arch}.{host_suffix}"
            shutil.copy2(host_binary, addon / "native/bin" / host_binary.name)
            for configuration in ("Debug", "Release"):
                destination = sdk / ".dependencies/godot-api/api" / configuration
                destination.mkdir(parents=True)
                for dll in (api / "api" / configuration).glob("*.dll"):
                    shutil.copy2(dll, destination / dll.name)
            (stage / ".godot").mkdir()
            (stage / ".godot/extension_list.cfg").write_text("res://addons/wol_engine/native/spatial.gdextension\n")
            preset = stage / "export_presets.cfg"
            text = preset.read_text()
            numeric = version.removeprefix("v")
            if numeric and all(c in "0123456789." for c in numeric):
                text = text.replace('application/short_version="0.1.0"', f'application/short_version="{numeric}"')
                text = text.replace('application/version="0.1.0"', f'application/version="{numeric}"')
            if self.args.target == "android-arm64":
                # The signing key stays outside the checkout; the staged preset carries it.
                text = text.replace('keystore/release=""', f'keystore/release="{self.args.keystore}"')
                text = text.replace('keystore/release_user=""', f'keystore/release_user="{self.args.keystore_user}"')
                text = text.replace('keystore/release_password=""', f'keystore/release_password="{self.args.keystore_password}"')
            if self.args.target == "ios-arm64":
                # The Apple team and its signing identity stay outside the checkout; the staged
                # preset carries them.
                if self.args.project_only:
                    # Without an Apple identity the export stops at the Xcode project, which
                    # still builds the player's code and carries the engine's library.
                    text = text.replace('application/export_project_only=false', 'application/export_project_only=true')
                    text = text.replace('application/code_sign_identity_debug="Apple Development"',
                                        'application/code_sign_identity_debug="-"')
                    text = text.replace('application/code_sign_identity_release="Apple Distribution"',
                                        'application/code_sign_identity_release="-"')
                    if not self.args.team_id:
                        text = text.replace('application/app_store_team_id=""', 'application/app_store_team_id="UNSIGNED"')
                else:
                    text = text.replace('application/app_store_team_id=""', f'application/app_store_team_id="{self.args.team_id}"')
                    text = text.replace('application/code_sign_identity_release="Apple Distribution"',
                                        f'application/code_sign_identity_release="{self.args.signing_identity}"')
            preset.write_text(text)
            # The editor loads Debug autoloads during import; the player is published as ExportRelease.
            self.run("dotnet", "build", stage / "Vagrant.csproj", "-c", "Debug", "--nologo")
            self.run("dotnet", "build", stage / "Vagrant.csproj", "-c", "ExportRelease", "--nologo")
            self.run(editor, "--headless", "--editor", "--import", "--path", stage, "--quit")
            command = [editor, "--headless", "--path", stage, "--export-release", self.preset, output / self.executable]
            if self.args.target == "android-arm64":
                # A Gradle build works in the project's own Android source template, which the
                # editor installs beside the export it belongs to.
                command.append("--install-android-build-template")
            self.run(*command)
            if self.args.target == "ios-arm64":
                # The ahead-of-time compiler's own packages are the runtime the application carries.
                # The SDK keeps its restore output beside the project it belongs to.
                assets = [path for path in sorted(stage.rglob("project.assets.json"))
                          if "ExportRelease" in path.parts]
                if not assets:
                    assets = sorted(stage.rglob("project.assets.json"))
                self.aot_packages = json.loads(assets[0].read_text()).get("libraries", {}) if assets else {}
                # The exporter builds the application with Xcode and leaves its project, its
                # resources and the archive it made beside the package. Only the package is the
                # release.
                if not self.args.project_only:
                    stem = Path(self.executable).stem
                    leftovers = list(output.glob("*.xcodeproj")) + list(output.glob("*.xcarchive"))
                    leftovers += [output / stem] + list(output.glob("*.pck"))
                    for leftover in leftovers:
                        if leftover.is_dir():
                            shutil.rmtree(leftover)
                        elif leftover.is_file():
                            leftover.unlink()
                    package = output / self.executable
                    if not package.is_file():
                        packages = list(output.glob("*.ipa"))
                        if len(packages) != 1:
                            raise RuntimeError("The iOS export did not produce an application package.")
                        packages[0].rename(package)
        if self.native_platform == "macos":
            self.run("codesign", "--force", "--deep", "--sign", "-", "--preserve-metadata=entitlements", output / self.executable)
            self.run("codesign", "--verify", "--deep", "--strict", output / self.executable)
        self.audit(output)
        shutil.copy2(self.root / "LICENSE", output / "LICENSE")
        shutil.copy2(self.root / "distribution/README.txt", output / "README.txt")
        notices = output / "licenses"
        notices.mkdir()
        for source in (self.root / "distribution").glob("GODOT-*.txt"):
            shutil.copy2(source, notices / source.name)
        shutil.copy2(self.engine / "licenses/WOL-THIRD-PARTY-NOTICES.txt", notices / "WOL-THIRD-PARTY-NOTICES.txt")
        shutil.copy2(self.engine / "licenses/PS1-SPU-LICENSE.txt", notices / "PS1-SPU-LICENSE.txt")
        # The self-contained .NET runtime is distributed under its own MIT/third-party notices.
        runtime_notices = 0
        dependencies = {deps.name: deps.read_text() for deps in output.rglob("Vagrant.deps.json")}
        if self.args.target == "android-arm64":
            # A phone's player carries its dependencies inside its own package.
            with zipfile.ZipFile(output / self.executable) as packed:
                for name in packed.namelist():
                    if name.endswith("Vagrant.deps.json"):
                        dependencies[name.rsplit("/", 1)[-1]] = packed.read(name).decode("utf-8")
        packages = set()
        for text in dependencies.values():
            for dependency in json.loads(text).get("libraries", {}):
                name, _, number = dependency.partition("/")
                if "Microsoft.NETCore.App.Runtime." in name:
                    packages.add((name.removeprefix("runtimepack."), number))
        if self.args.target == "ios-arm64":
            # The iOS player carries no managed assembly: its code is compiled ahead of time, and
            # the compiler that built it is the runtime the application carries.
            for library, entry in self.aot_packages.items():
                name, _, number = library.partition("/")
                if entry.get("type") == "package" and ("ILCompiler" in name or "NETCore.App.Runtime" in name):
                    packages.add((name.removeprefix("runtimepack."), number))
        for name, number in sorted(packages):
            package = self.package_directory(name, number)
            carried = 0
            for filename in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
                source = package / filename
                if not source.is_file():
                    continue
                shutil.copy2(source, notices / f"DOTNET-{name}-{filename}")
                runtime_notices += 1
                carried += 1
            if not carried:
                raise RuntimeError("Missing .NET runtime notice: " + str(package))
        if runtime_notices == 0:
            raise RuntimeError("The self-contained .NET runtime/notices could not be identified.")
        native = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in output.rglob("*spatial*") if p.is_file()}
        if self.args.target == "android-arm64" or (self.args.target == "ios-arm64" and not self.args.project_only):
            # A phone's package carries the engine's library inside it.
            with zipfile.ZipFile(output / self.executable) as packed:
                native = {name.rsplit("/", 1)[-1]: hashlib.sha256(packed.read(name)).hexdigest()
                          for name in packed.namelist() if "spatial" in name}
        manifest = {
            "version": version, "target": self.args.target,
            **identity,
            "engine_commit": self.runtime["commit"],
            "engine_binary_commit": self.runtime.get("binary_commit", self.runtime["commit"]),
            "godot": self.VERSION, "native_sha256": native,
            "engine_package_sha256": self.runtime["targets"][self.args.target]["sha256"],
            "disc_content_included": False, "engine_source_included": False,
        }
        (output / "BUILD.json").write_text(json.dumps(manifest, indent=2) + "\n")
        if self.args.target in self.RUNNABLE and self.HOSTS[self.args.target] == {platform.system()}:
            executable = output / self.executable
            if platform.system() == "Darwin":
                with (executable / "Contents/Info.plist").open("rb") as info:
                    executable = executable / "Contents/MacOS" / plistlib.load(info)["CFBundleExecutable"]
            executable.chmod(executable.stat().st_mode | 0o111)
            with tempfile.TemporaryDirectory(prefix="vagrant-no-disc-", ignore_cleanup_errors=True) as empty:
                self.run(executable, "--headless", "--", "--verify-package", "--install-root=" + empty, cwd=output)
        archive = output.parent / f"ProjectVagrant-{version}-{self.args.target}.zip"
        with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as packed:
            for file in sorted(output.rglob("*")):
                if file.is_file():
                    packed.write(file, Path("ProjectVagrant") / file.relative_to(output))
        archive.with_suffix(".zip.sha256").write_text(
            hashlib.sha256(archive.read_bytes()).hexdigest() + "  " + archive.name + "\n",
            encoding="utf-8", newline="\n")
        print("PLAYER_ARCHIVE:", archive, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("target", choices=DesktopRelease.TARGETS, nargs="?")
    parser.add_argument("--version", default="development")
    parser.add_argument("--output")
    parser.add_argument("--vendor-runtime", nargs="+", metavar="SDK_ZIP", help="Vendor the upstream release SDKs; this maintainer operation is never run by CI")
    parser.add_argument("--verify-projection", action="store_true", help="Run synthetic attached-rig projection checks without game data")
    parser.add_argument("--prepare", action="store_true", help="Prepare the public editor/templates against vendored API binaries for development")
    parser.add_argument("--audit", type=Path, help="Audit an existing player directory without building")
    parser.add_argument("--keystore", help="Android signing key, kept outside the checkout")
    parser.add_argument("--keystore-user", help="Android signing key's alias")
    parser.add_argument("--keystore-password", help="Android signing key's password")
    parser.add_argument("--team-id", help="Apple team that owns the iOS application")
    parser.add_argument("--signing-identity", help="Apple signing identity for the iOS application")
    parser.add_argument("--project-only", action="store_true",
                        help="Export the iOS Xcode project without signing it, for a build check without an Apple identity")
    args = parser.parse_args()
    release = DesktopRelease(args)
    try:
        if args.vendor_runtime:
            release.vendor()
        elif not args.target:
            parser.error("a desktop target is required")
        elif args.verify_projection:
            release.verify_projection()
        elif args.prepare:
            editor, _ = release.prepare()
            print("QUALIFIED_EDITOR:", editor)
        elif args.audit:
            release.prepare()
            release.audit(args.audit.resolve())
            print("PACKAGE_FILES_OK")
        else:
            release.build()
    except (RuntimeError, OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, "BUILD_FAILED: " + str(error) + "\n")
