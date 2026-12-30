"""Validate versioned Store content and plan changes to a cloned submission."""
import copy
import hashlib
import json
import re
import struct
import subprocess
import sys
import zlib
from dataclasses import dataclass, field
from pathlib import Path
from xml.etree import ElementTree

SIZES = {
    "Icon": {(300, 300)},
    "StoreLogoSquare": {(1080, 1080), (2160, 2160)},
    "StoreLogo9x16": {(720, 1080), (1440, 2160)},
    "PromotionalArt16x9": {(1920, 1080), (3840, 2160)},
    "PromotionalArtwork2400X1200": {(2400, 1200)},
    "Thumbnail": {(1920, 1080)},
}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate listing key {key}")
        result[key] = value
    return result


def asset(root, name, suffixes):
    require(isinstance(name, str) and "\\" not in name, "Invalid Store file name")
    path = root / name
    require(not Path(name).is_absolute() and ".." not in Path(name).parts and
            path.resolve().is_relative_to(root.resolve()) and path.is_file() and
            path.suffix.lower() in suffixes, f"Invalid or missing Store file {name}")
    return path


def text(value, limit, key):
    require(isinstance(value, str) and value.strip() and "\x00" not in value and
            len(value.encode("utf-16-le")) <= limit * 2, f"Invalid {key} (limit {limit})")
    return value.strip()


def png(path, kind):
    require(path.stat().st_size <= 50_000_000, f"Oversized image {path}")
    with path.open("rb") as stream:
        require(stream.read(8) == b"\x89PNG\r\n\x1a\n", f"Expected PNG {path}")
        seen_data = False
        first = True
        while True:
            header = stream.read(8)
            require(len(header) == 8, f"Truncated PNG {path}")
            length, tag = struct.unpack(">I4s", header)
            require(length <= 50_000_000, "Invalid PNG chunk")
            data = stream.read(length)
            require(len(data) == length and stream.read(4) == struct.pack(">I", zlib.crc32(tag + data)),
                    f"Corrupt PNG {path}")
            if first:
                require(tag == b"IHDR" and length == 13, "Invalid PNG header")
                size = struct.unpack(">II", data[:8])
                if kind == "Screenshot":
                    valid = 1366 <= max(size) <= 3840 and 768 <= min(size) <= 2160
                else:
                    valid = size in SIZES[kind]
                require(valid, f"Invalid {kind} dimensions {size} for {path}")
                first = False
            if tag == b"IDAT" and length:
                seen_data = True
            if tag == b"IEND":
                require(seen_data and not length and not stream.read(1), f"Incomplete PNG {path}")
                return


def filename(path, prefix):
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    return f"{prefix}-{digest}{path.suffix.lower()}"


def notes(version):
    require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version), "Invalid release version")
    value = Path(f"docs/release-notes/{version}.md").read_text(encoding="utf-8-sig")
    value = re.sub(r"\A#+ .*?\n", "", value)
    value = re.sub(r"\[([^]]+)\]\([^)]+\)", r"\1", value)
    return value.replace("**", "").replace("`", "").strip()


@dataclass
class Listing:
    fields: dict = field(default_factory=dict)
    images: dict = field(default_factory=dict)
    trailers: list = field(default_factory=list)
    files: dict = field(default_factory=dict)


def load(root=Path("store"), version=None):
    require(not root.is_symlink(), "Store directory must be local")
    config = asset(root, "listing.json", {".json"})
    spec = json.loads(config.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)
    require(set(spec) <= {"locales", "trailers"} and isinstance(spec.get("locales"), dict)
            and spec["locales"], "Expected Store locales")
    result = Listing()
    for locale, item in spec["locales"].items():
        lang = locale.lower()
        require(re.fullmatch(r"[a-z]{2,3}(-[a-z0-9]{2,8})*", lang) and lang not in result.fields,
                f"Invalid or duplicate locale {locale}")
        require(isinstance(item, dict) and set(item) <= {
            "description", "shortDescription", "features", "keywords", "releaseNotes",
            "useReleaseNotes", "images"}, f"Unknown listing field for {locale}")
        fields = result.fields[lang] = {}
        for key, limit in (("description", 10000), ("releaseNotes", 1500)):
            if key in item:
                file = asset(root, item[key], {".txt"})
                fields[key] = text(file.read_text(encoding="utf-8-sig").strip(), limit, key)
        if "shortDescription" in item:
            fields["shortDescription"] = text(item["shortDescription"], 1000, "shortDescription")
        for key, count, limit in (("features", 20, 200), ("keywords", 7, 30)):
            if key in item:
                values = item[key]
                require(isinstance(values, list) and 0 < len(values) <= count, f"Invalid {key} count")
                fields[key] = [text(v, limit, key) for v in values]
        automatic = item.get("useReleaseNotes", False)
        require(isinstance(automatic, bool) and not (automatic and "releaseNotes" in item),
                "Choose one release notes source")
        if automatic and version:
            fields["releaseNotes"] = text(notes(version), 1500, "releaseNotes")
        images = item.get("images", {})
        require(isinstance(images, dict), "Expected image groups")
        for kind, entries in images.items():
            require(kind == "Screenshot" or (kind in SIZES and kind != "Thumbnail"), "Unknown image type")
            require(isinstance(entries, list) and 0 < len(entries) <= (10 if kind == "Screenshot" else 1),
                    f"Invalid {kind} count")
            group = result.images[lang, kind] = []
            for entry in entries:
                require(set(entry) <= {"file", "caption"}, "Invalid image fields")
                path = asset(root, entry["file"], {".png"})
                png(path, kind)
                name = filename(path, f"{lang}-{kind}")
                require(name not in result.files, "Duplicate listing image")
                result.files[name] = path
                caption = text(entry["caption"], 200, "caption") if "caption" in entry else ""
                group.append({"fileName": name, "imageType": kind, "description": caption})
    require(isinstance(spec.get("trailers", []), list), "Expected a list of trailers")
    for entry in spec.get("trailers", []):
        require(set(entry) == {"file", "locales"} and entry["locales"], "Invalid trailer")
        path = asset(root, entry["file"], {".mp4", ".mov"})
        name = filename(path, "trailer")
        require(name not in result.files and len(result.trailers) < 15, "Duplicate or excess trailer")
        info = subprocess.check_output([
            "ffprobe", "-v", "error", "-protocol_whitelist", "file", "-f", "mov",
            "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0",
            str(path)], timeout=30)
        require(info.strip() == b"1920,1080", "Expected a 1920x1080 trailer")
        result.files[name] = path
        localized = {}
        for locale, details in entry["locales"].items():
            lang = locale.lower()
            require(lang in result.fields and lang not in localized and set(details) == {"title", "thumbnail"},
                    "Invalid trailer locale or fields")
            thumb = asset(root, details["thumbnail"], {".png"})
            png(thumb, "Thumbnail")
            image = filename(thumb, lang + "-thumb")
            result.files[image] = thumb
            localized[lang] = {"title": text(details["title"], 255, "trailer title"),
                               "imageList": [{"fileName": image, "description": details["title"]}]}
        result.trailers.append({"videoFileName": name, "trailerAssets": localized})
    return result


@dataclass
class Plan:
    changes: list = field(default_factory=list)
    files: dict = field(default_factory=dict)


def apply(submission, listing):
    """Patch only managed fields. Reapplying to the saved draft must yield no changes."""
    plan = Plan()
    locales = {key.lower(): value["baseListing"] for key, value in submission["listings"].items()}
    require(len(locales) == len(submission["listings"]), "Ambiguous Store locale")
    for lang, fields in listing.fields.items():
        require(lang in locales, f"Missing existing Store locale {lang}")
        base = locales[lang]
        for key, value in fields.items():
            existing = base.get(key)
            if isinstance(existing, str):
                existing = existing.replace("\r\n", "\n").strip()
            if existing != value:
                plan.changes.append(f"{lang}.{key}")
                base[key] = value
    for (lang, kind), desired in listing.images.items():
        images = locales[lang]["images"]
        active = [i for i in images if i["imageType"] == kind and i["fileStatus"] != "PendingDelete"]
        require(all(i["fileStatus"] in ("PendingUpload", "Uploaded") for i in active),
                "Unexpected listing image status")
        by_name = {i["fileName"]: i for i in active}
        require(len(by_name) == len(active), "Ambiguous listing image names")
        if [(i["fileName"], i.get("description") or "") for i in active] == [
                (i["fileName"], i["description"]) for i in desired]:
            continue
        plan.changes.append(f"{lang}.{kind}")
        keep = {i["fileName"] for i in desired}
        others = [i for i in images if i["imageType"] != kind or i["fileStatus"] == "PendingDelete"]
        for image in active:
            if image["fileName"] not in keep:
                others.append(dict(image, fileStatus="PendingDelete"))
        for image in desired:
            name = image["fileName"]
            if name in by_name:
                others.append({**by_name[name], **image})
            else:
                plan.files[name] = listing.files[name]
                others.append(dict(image, fileStatus="PendingUpload"))
        locales[lang]["images"] = others
    for trailer in listing.trailers:
        trailers = submission.get("trailers")
        require(isinstance(trailers, list), "Store trailer support unavailable")
        name = trailer["videoFileName"]
        existing = next((t for t in trailers if t["videoFileName"] == name), None)
        if existing:
            for lang, data in trailer["trailerAssets"].items():
                old = {k.lower(): v for k, v in existing["trailerAssets"].items()}.get(lang)
                require(old and old["title"] == data["title"] and
                        old["imageList"][0]["fileName"] == data["imageList"][0]["fileName"],
                        "Review changes to existing trailer metadata separately")
            continue
        require(len(trailers) < 15, "Store trailer limit reached")
        plan.changes.append(name)
        trailers.append(copy.deepcopy(trailer))
        plan.files[name] = listing.files[name]
        for data in trailer["trailerAssets"].values():
            thumb = data["imageList"][0]["fileName"]
            plan.files[thumb] = listing.files[thumb]
    return plan


if __name__ == "__main__":
    validated = load()
    if sys.argv[1:] == ["--release"]:
        version = ElementTree.parse("Directory.Build.props").findtext(".//MuesliVersion")
        require(version, "Missing MuesliVersion")
        load(version=version.strip())
    print(f"Validated {len(validated.fields)} locales and {len(validated.files)} media files.")
