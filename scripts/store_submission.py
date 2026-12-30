"""Submit only the verified Windows Store MSIX, leaving publication manual."""
import hashlib
import json
import os
import re
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile
from pathlib import Path
from xml.etree import ElementTree

RESOURCE = "https://manage.devcenter.microsoft.com"
PRODUCT = "9NL9X2427H2F"


def require(ok, message):
    if not ok:
        raise ValueError(message)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def request(url, method="GET", data=None, headers=None):
    # Never log tokens, SAS URLs, request bodies or raw HTTP exceptions.
    req = urllib.request.Request(url, data, headers or {}, method=method)
    try:
        with urllib.request.build_opener(NoRedirect).open(req, timeout=300) as response:
            if hasattr(data, "read"):
                require(response.status == 201, "Blob upload was not confirmed")
                return
            return json.loads(response.read() or b"{}")
    except urllib.error.HTTPError as error:
        raise ValueError(f"{method} {req.host} returned HTTP {error.code}") from None


def access_token():
    env = os.environ
    tenant = uuid.UUID(env["PARTNER_CENTER_TENANT_ID"])
    client = uuid.UUID(env["PARTNER_CENTER_CLIENT_ID"])
    audience = urllib.parse.urlencode({"audience": "api://AzureADTokenExchange"})
    url = env["ACTIONS_ID_TOKEN_REQUEST_URL"]
    assertion = request(url + ("&" if "?" in url else "?") + audience,
                        headers={"Authorization": "Bearer " + env["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]})
    form = urllib.parse.urlencode({
        "client_id": client,
        "grant_type": "client_credentials",
        "scope": RESOURCE + "/.default",
        "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
        "client_assertion": assertion["value"],
    })
    return request(f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token",
                   "POST", form.encode(), {"Content-Type": "application/x-www-form-urlencoded"})["access_token"]


def verified_package(root, identity, sha, version):
    report = json.loads((root / "store-submission-report.json").read_text(encoding="utf-8-sig"))
    packages = list(root.rglob("*.msix"))
    require(len(packages) == 1, "Expected exactly one Store MSIX")
    package = packages[0]
    require(report["storeId"] == identity["storeId"] == PRODUCT and
            report["storeIdentity"] == identity and report["gitHead"] == sha and
            report["version"] == version + ".0" and
            report["package"] == package.name == f"Muesli.Windows.WinUI_{version}_x64.msix" and
            all(report[key] is True for key in ("unsignedForStoreSubmission", "payloadChecksPassed",
                                                "productTestsPassed")), "Store evidence mismatch")
    with package.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    require(digest == report["sha256"].lower(), "MSIX hash mismatch")
    with zipfile.ZipFile(package) as archive:
        manifest = ElementTree.fromstring(archive.read("AppxManifest.xml"))
        node = manifest.find("{*}Identity")
        require("AppxSignature.p7x" not in archive.namelist() and node is not None and
                node.get("Name") == identity["packageName"] and
                node.get("Publisher") == identity["publisher"] and
                node.get("Version") == report["version"] and
                node.get("ProcessorArchitecture") == "x64", "Store manifest mismatch")
    print(f"Verified {package.name} at {sha}, SHA256 {digest}", flush=True)
    return package


def upload(url, package):
    parsed = urllib.parse.urlsplit(url)
    require(parsed.scheme == "https" and parsed.hostname and
            parsed.hostname.endswith(".blob.core.windows.net") and parsed.query,
            "Expected Azure Blob upload URL")
    with tempfile.TemporaryFile() as stream:
        with zipfile.ZipFile(stream, "w") as archive:
            archive.write(package, package.name)
        headers = {"Content-Length": str(stream.tell()), "x-ms-blob-type": "BlockBlob",
                   "x-ms-version": "2021-12-02", "Content-Type": "application/zip"}
        stream.seek(0)
        request(url, "PUT", stream, headers)


def previous(submission, version):
    packages = submission["applicationPackages"]
    require(len(packages) == 1 and packages[0]["fileStatus"] == "Uploaded" and
            packages[0]["architecture"].lower() == "x64", "Review existing Store package set")
    old = packages[0]["version"]
    require(re.fullmatch(r"\d+\.\d+\.\d+\.\d+", old) and
            tuple(map(int, old.split("."))) < tuple(map(int, (version + ".0").split("."))),
            "Store version must increase")
    return packages[0]


def submit(api, identity, mode, package=None, version=None):
    app = api("")
    require(app["id"] == identity["storeId"] == PRODUCT, "Wrong Store product")
    # Partner Center can omit packageFamilyName. The write path has already
    # verified the MSIX name and publisher against the pinned Store identity.
    if "packageIdentityName" not in app and mode == "check":
        print("Missing packageIdentityName. Uploads require this field.")
    else:
        require(app.get("packageIdentityName") == identity["packageName"],
                "Missing or incorrect packageIdentityName")
    for key, expected in (("packageFamilyName", identity["packageFamilyName"]),
                          ("publisherName", identity["publisher"])):
        if key in app:
            require(app[key] == expected, f"Incorrect {key}")
        else:
            print(f"Partner Center omitted {key}.")
    live = app["lastPublishedApplicationSubmission"]["id"]
    require(re.fullmatch(r"[A-Za-z0-9-]+", live), "Missing published submission")
    current = api("/submissions/" + live)
    require(current.get("id") == live, "Unexpected published submission")
    print(f"Connected to {PRODUCT}. Pending submission: {bool(app.get('pendingApplicationSubmission'))}")
    if mode == "check":
        return
    require(mode in ("draft", "submit") and package, "Invalid submission request")
    require(not app.get("pendingApplicationSubmission"), "Existing submission left untouched")
    old = previous(current, version)
    draft = api("/submissions", "POST")
    sid = draft["id"]
    require(re.fullmatch(r"[A-Za-z0-9-]+", sid) and sid != live, "Invalid draft ID")
    print(f"Created submission {sid}. Preserve this ID for recovery.", flush=True)
    path = "/submissions/" + sid
    require(draft["status"] == "PendingCommit" and previous(draft, version)["version"] == old["version"],
            "Unexpected draft state")
    prior = draft["applicationPackages"][0]
    prior["fileStatus"] = "PendingDelete"
    draft["applicationPackages"].append({
        "fileName": package.name, "fileStatus": "PendingUpload",
        "minimumDirectXVersion": prior["minimumDirectXVersion"],
        "minimumSystemRam": prior["minimumSystemRam"],
    })
    draft["targetPublishMode"] = "Manual"
    updated = api(path, "PUT", draft)
    require(updated["id"] == sid and updated["targetPublishMode"] == "Manual", "Unsafe update")
    upload(draft["fileUploadUrl"], package)
    saved = api(path)
    active = [p for p in saved["applicationPackages"] if p["fileStatus"] != "PendingDelete"]
    require(saved["id"] == sid and saved["status"] == "PendingCommit" and
            saved["targetPublishMode"] == "Manual" and len(active) == 1 and
            active[0]["fileName"] == package.name and active[0]["fileStatus"] in ("PendingUpload", "Uploaded"),
            "Check saved draft before certification")
    if mode == "submit":
        api(path + "/commit", "POST")
    print(f"Store {mode} succeeded for {sid}. Publication remains manual.")


def main():
    env = os.environ
    require(env["GITHUB_REF"] == "refs/heads/main" and env["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and env["GITHUB_REPOSITORY"].lower() == "muesli-hq/muesli-windows", "Expected main release")
    identity = json.loads(Path("windows-native/store-identity.json").read_text())
    mode = env["STORE_SUBMISSION"]
    version = env.get("VERSION")
    package = None
    if mode != "check":
        package = verified_package(Path("store-package"), identity, env["GITHUB_SHA"], version)
    token = access_token()

    def api(path, method="GET", body=None):
        data = None if body is None else json.dumps(body).encode()
        return request(f"{RESOURCE}/v1.0/my/applications/{PRODUCT}{path}", method, data,
                       {"Authorization": "Bearer " + token, "Content-Type": "application/json"})

    submit(api, identity, mode, package, version)


if __name__ == "__main__":
    try:
        main()
    except (KeyError, ValueError) as error:
        sys.exit(str(error))
    except Exception as error:
        sys.exit(f"Store operation stopped ({type(error).__name__}). Inspect Partner Center before retrying.")
