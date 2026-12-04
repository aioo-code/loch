"""Build Loch's x64 Windows Installer package with Windows' MSI and CAB APIs."""

import ctypes as ct
from contextlib import contextmanager
import os
from pathlib import Path
import subprocess
import sys
import uuid


UPGRADE = uuid.UUID("cee6d34e-1c16-4387-a64b-ff57fb5c184e")
FEATURE = "LochApp"

# The standard action sequence and table formats are documented by Windows Installer.
# https://learn.microsoft.com/windows/win32/msi/database-tables
INSTALL = (
    ("FindRelatedProducts", "", 25), ("LaunchConditions", "", 100),
    ("CostInitialize", "", 800), ("FileCost", "", 900), ("CostFinalize", "", 1000),
    ("InstallValidate", "", 1400), ("InstallInitialize", "", 1500),
    ("RemoveExistingProducts", "LOCHPREVIOUS", 1525), ("ProcessComponents", "", 1600),
    ("UnpublishFeatures", "", 1800), ("RemoveRegistryValues", "", 2600),
    ("RemoveShortcuts", "", 3200), ("RemoveFiles", "", 3500),
    ("InstallFiles", "", 4000), ("CreateShortcuts", "", 4500), ("WriteRegistryValues", "", 5000),
    ("RegisterUser", "", 6000), ("RegisterProduct", "", 6100),
    ("PublishFeatures", "", 6300), ("PublishProduct", "", 6400), ("InstallFinalize", "", 6600),
)
ADMIN = (
    ("CostInitialize", "", 800), ("FileCost", "", 900), ("CostFinalize", "", 1000),
    ("InstallValidate", "", 1400), ("InstallInitialize", "", 1500),
    ("InstallAdminPackage", "", 3900), ("InstallFiles", "", 4000), ("InstallFinalize", "", 6600),
)


def guid(value):
    return "{" + str(value).upper() + "}"


def resource_id(prefix, path):
    return prefix + uuid.uuid5(UPGRADE, path.as_posix().casefold()).hex


class InstallerDatabase:
    def __init__(self, package):
        self.stage = package.parent
        self.api = ct.WinDLL("msi", use_last_error=True)
        handle, result, text, pointer = ct.c_uint, ct.c_uint, ct.c_wchar_p, ct.c_void_p
        ref = ct.POINTER(handle)
        signatures = {
            "MsiOpenDatabaseW": (result, [text, pointer, ref]),
            "MsiDatabaseImportW": (result, [handle, text, text]),
            "MsiDatabaseOpenViewW": (result, [handle, text, ref]),
            "MsiCreateRecord": (handle, [handle]),
            "MsiRecordSetStringW": (result, [handle, handle, text]),
            "MsiRecordSetStreamW": (result, [handle, handle, text]),
            "MsiViewExecute": (result, [handle, handle]),
            "MsiDatabaseCommit": (result, [handle]),
            "MsiCloseHandle": (result, [handle]),
        }
        for name, (restype, argtypes) in signatures.items():
            function = getattr(self.api, name)
            function.restype, function.argtypes = restype, argtypes
        self.handle = handle()
        # MSIDBOPEN_CREATE creates a new transacted database.
        self.call("MsiOpenDatabaseW", str(package), 3, ct.byref(self.handle))

    def call(self, method, *args):
        status = getattr(self.api, method)(*args)
        if status:
            raise OSError(status, f"{method}: {ct.FormatError(status).strip()}")

    def table(self, name, definition, keys, rows):
        columns, types = zip(*(column.split(":") for column in definition.split()))
        records = [columns, types, (name, *keys.split()), *rows]
        archive = self.stage / (name + ".idt")
        archive.write_bytes(("\r\n".join("\t".join(map(str, row)) for row in records) + "\r\n").encode("ascii"))
        try:
            self.call("MsiDatabaseImportW", self.handle, str(self.stage), archive.name)
        except OSError as error:
            raise RuntimeError(f"Could not import {name}") from error

    def stream(self, table, column, name, file):
        view = ct.c_uint()
        self.call("MsiDatabaseOpenViewW", self.handle,
                  f"INSERT INTO `{table}` (`Name`, `{column}`) VALUES (?, ?)", ct.byref(view))
        record = self.api.MsiCreateRecord(2)
        try:
            if not record:
                raise RuntimeError("Could not allocate an installer record")
            self.call("MsiRecordSetStringW", record, 1, name)
            self.call("MsiRecordSetStreamW", record, 2, str(file))
            self.call("MsiViewExecute", view, record)
        finally:
            if record:
                self.call("MsiCloseHandle", record)
            self.call("MsiCloseHandle", view)

    @classmethod
    @contextmanager
    def create(cls, path):
        database = cls(path)
        try:
            yield database
            database.call("MsiDatabaseCommit", database.handle)
        finally:
            database.call("MsiCloseHandle", database.handle)


def build_cabinet(stage, files):
    directives = stage / "payload.ddf"
    lines = [
        ".OPTION EXPLICIT", ".Set Cabinet=on", ".Set Compress=on", ".Set CompressionType=LZX",
        ".Set MaxDiskSize=0", ".Set CabinetNameTemplate=Loch.cab",
        '.Set DiskDirectory1="' + str(stage) + '"',
        '.Set InfFileName="' + str(stage / "payload.inf") + '"',
        '.Set RptFileName="' + str(stage / "payload.rpt") + '"',
    ]
    lines += [f'"{source}" "{identifier}"' for identifier, source in files]
    directives.write_bytes(("\r\n".join(lines) + "\r\n").encode("mbcs"))
    makecab = Path(os.environ["SystemRoot"]) / "System32/makecab.exe"
    subprocess.run([str(makecab), "/v0", "/f", str(directives)], check=True, cwd=stage)
    return stage / "Loch.cab"


def build(payload, package, version):
    directories = [
        ("TARGETDIR", "", "SourceDir"), ("ProgramFiles64Folder", "TARGETDIR", "."),
        ("INSTALLFOLDER", "ProgramFiles64Folder", "Loch"),
        ("ProgramMenuFolder", "TARGETDIR", "."), ("System64Folder", "TARGETDIR", "."),
    ]
    known = {Path("."): "INSTALLFOLDER"}
    components = [("LochStartMenu", guid(uuid.uuid5(UPGRADE, "shortcut")), "ProgramMenuFolder", 260, "", "ShortcutMarker")]
    files, cabinet_files = [], []
    for source in sorted(payload.rglob("*")):
        if not source.is_file():
            continue
        relative = source.relative_to(payload)
        for folder in reversed(relative.parents):
            if folder not in known:
                identifier = resource_id("D", folder)
                directories.append((identifier, known[folder.parent], folder.name))
                known[folder] = identifier
        file_id = resource_id("F", relative)
        component = resource_id("C", relative)
        components.append((component, guid(uuid.uuid5(UPGRADE, relative.as_posix().casefold())), known[relative.parent], 256, "", file_id))
        files.append((file_id, component, source.name, source.stat().st_size, "", "", 16384, len(files) + 1))
        cabinet_files.append((file_id, source))

    cabinet = build_cabinet(package.parent, cabinet_files)
    with InstallerDatabase.create(package) as db:
        db.table("_SummaryInformation", "PropertyId:i2 Value:l255", "PropertyId", [
            (1, 1252), (2, "Installation Database"), (3, "Loch"), (4, "AiOO"), (7, "x64;1033"),
            (9, guid(uuid.uuid4())), (14, 500), (15, 2), (19, 2),
        ])
        db.table("Property", "Property:s72 Value:l0", "Property", [
            ("ProductCode", guid(uuid.uuid5(UPGRADE, version))), ("ProductName", "Loch"),
            ("ProductLanguage", 1033), ("ProductVersion", version), ("Manufacturer", "AiOO"),
            ("ALLUSERS", 1), ("UpgradeCode", guid(UPGRADE)), ("SecureCustomProperties", "LOCHPREVIOUS;LOCHNEWER"),
            ("ARPURLINFOABOUT", "https://github.com/aioo-code/loch"), ("ARPPRODUCTICON", "LochIcon"),
        ])
        db.table("Directory", "Directory:s72 Directory_Parent:S72 DefaultDir:l255", "Directory", directories)
        db.table("Component", "Component:s72 ComponentId:S38 Directory_:s72 Attributes:i2 Condition:S255 KeyPath:S72", "Component", components)
        db.table("Feature", "Feature:s38 Feature_Parent:S38 Title:L64 Description:L255 Display:I2 Level:i2 Directory_:S72 Attributes:i2", "Feature",
                 [(FEATURE, "", "Loch", "", 1, 1, "INSTALLFOLDER", 0)])
        db.table("FeatureComponents", "Feature_:s38 Component_:s72", "Feature_ Component_", [(FEATURE, row[0]) for row in components])
        db.table("File", "File:s72 Component_:s72 FileName:l255 FileSize:i4 Version:S72 Language:S20 Attributes:I2 Sequence:i4", "File", files)
        db.table("Media", "DiskId:i2 LastSequence:i4 DiskPrompt:L64 Cabinet:S255 VolumeLabel:S32 Source:S72", "DiskId",
                 [(1, len(files), "", "#Loch.cab", "", "")])
        db.table("Registry", "Registry:s72 Root:i2 Key:l255 Name:L255 Value:L0 Component_:s72", "Registry",
                 [("ShortcutMarker", -1, r"Software\AiOO\Loch", "StartMenu", "#1", "LochStartMenu")])
        db.table("Shortcut", "Shortcut:s72 Directory_:s72 Name:l128 Component_:s72 Target:s72 Arguments:S255 Description:L255 Hotkey:I2 Icon_:S72 IconIndex:I2 ShowCmd:I2 WkDir:S72",
                 "Shortcut", [("LochShortcut", "ProgramMenuFolder", "Loch", "LochStartMenu",
                                r"[System64Folder]WindowsPowerShell\v1.0\powershell.exe",
                                '-NoProfile -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "[INSTALLFOLDER]Start-Loch.ps1"',
                                "Open Loch", "", "LochIcon", 0, 1, "INSTALLFOLDER")])
        db.table("Upgrade", "UpgradeCode:s38 VersionMin:S20 VersionMax:S20 Language:S255 Attributes:i4 Remove:S255 ActionProperty:s72",
                 "UpgradeCode VersionMin VersionMax Language Attributes", [
                     (guid(UPGRADE), "", version, "", 0, "", "LOCHPREVIOUS"),
                     (guid(UPGRADE), version, "", "", 2, "", "LOCHNEWER"),
                 ])
        db.table("LaunchCondition", "Condition:s255 Description:l255", "Condition",
                 [("NOT LOCHNEWER", "A newer version of Loch is already installed.")])
        columns = "Action:s72 Condition:S255 Sequence:I2"
        db.table("InstallExecuteSequence", columns, "Action", INSTALL)
        db.table("AdminExecuteSequence", columns, "Action", ADMIN)
        db.table("InstallUISequence", columns, "Action", [*INSTALL[:5], ("ExecuteAction", "", 1300)])
        db.table("AdminUISequence", columns, "Action", [*ADMIN[:3], ("ExecuteAction", "", 1300)])
        db.table("Icon", "Name:s72 Data:v0", "Name", [])
        db.stream("Icon", "Data", "LochIcon", payload / "Assets" / "Loch.ico")
        db.stream("_Streams", "Data", "Loch.cab", cabinet)


if __name__ == "__main__":
    root, output, release_version = sys.argv[1:]
    build(Path(root).resolve(), Path(output).resolve(), release_version)
