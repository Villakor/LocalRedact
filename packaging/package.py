"""Create candidate archives on the macOS build host from explicit platform outputs."""
from pathlib import Path
import json, shutil, argparse, hashlib, plistlib, subprocess, tempfile, zipfile

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def package(mac, exe, target, notices, sources):
    here = Path(__file__).resolve().parent
    app = "LocalRedact Community.app"
    binary = "LocalRedactCommunity"
    plist = plistlib.loads((mac/"Contents/Info.plist").read_bytes())
    version = plist["CommunityVersion"]
    if plist["CFBundleExecutable"] != binary or plist["CFBundleIdentifier"] != "local.redact.community.macos":
        raise ValueError("Unexpected application identity")
    if version != '1.0.0-rc.2' or exe.name != binary+'.exe':
        raise ValueError("Check release version and executable")
    allowed = ["Info.plist", "MacOS/"+binary, "Resources/Community.icns",
               "Resources/classifier.json", "_CodeSignature/CodeResources"]
    if any(p.is_symlink() for p in mac.rglob('*')) or exe.is_symlink():
        raise ValueError("Symbolic link in build")
    files = {str(p.relative_to(mac/'Contents')) for p in mac.rglob('*') if p.is_file()}
    if files != set(allowed): raise ValueError(files.symmetric_difference(allowed))
    subprocess.run(['codesign','--verify','--strict',mac],check=True)
    if sha(sources) != '350089fed3c895a1998c64c1bbd3569711998e60c7db930bf73e59f8ffdaaa07':
        raise ValueError("Unexpected rc.2 OCR source archive")
    with zipfile.ZipFile(sources) as src, zipfile.ZipFile(notices) as docs:
        if src.testzip() or docs.testzip():
            raise ValueError("Corrupt OCR sources or notices")
        manifest = src.read("BUILD-MANIFEST.json")
        if manifest != docs.read("BUILD-MANIFEST.json"):
            raise ValueError("Inconsistent OCR documentation")
        packages = json.loads(manifest)["packages"]
        checks = json.loads(src.read("sources.json"))
        if set(checks) != {Path(v["sourceArchive"]).name for v in packages.values()}:
            raise ValueError("Incomplete source set")
        for name,digest in checks.items():
            if hashlib.sha256(src.read("src/"+name)).hexdigest() != digest:
                raise ValueError(name)
        if not src.read("GPL-3.0.txt") or set(packages) != {v["package"] for v in json.loads(src.read("origins.json")).values()}:
            raise ValueError("Missing license or package")
    target.mkdir(parents=True,exist_ok=True)
    companion = target/("LocalRedact-Community-"+version+"-OCR-sources.zip")
    with sources.open("rb") as inp, companion.open("xb") as out:
        shutil.copyfileobj(inp,out)
    if sha(companion) != sha(sources): raise ValueError("Bad source copy")
    sums=[sha(companion)+'  '+companion.name]
    for system,contents,doc in [
        ("macOS-arm64",{app+"/Contents/"+name:mac/'Contents'/name for name in allowed},"mac"),
        ("Windows-x64",{exe.name:exe},"windows")
    ]:
        contents["LICENSE"] = here.parent/"LICENSE"
        if doc == 'windows':
            contents["OCR-SOURCES.md"] = here.parent/"OCR-SOURCES.md"
            with zipfile.ZipFile(notices) as bundle:
                if bundle.testzip() or not {'README.txt','components.csv','BUILD-MANIFEST.json'} <= set(bundle.namelist()):
                    raise ValueError("Invalid third-party notices")
            contents["THIRD-PARTY-NOTICES.zip"] = notices
        stem = "LocalRedact-Community-"+version+"-"+system
        archive = target/(stem+".zip")
        text = (here/(doc+'.txt')).read_text(encoding="utf-8")
        if version not in text: raise ValueError("Outdated guide")
        guide = text.replace('\n','\r\n').encode('utf-8-sig') if doc=='windows' else text.encode()
        with zipfile.ZipFile(archive,'x',zipfile.ZIP_DEFLATED) as z:
            for name,path in contents.items():z.write(path,stem+'/'+name)
            z.writestr(stem+'/Инструкция.txt',guide)
        with zipfile.ZipFile(archive) as z:
            if z.testzip() is not None or len(z.infolist())!=len(contents)+1:raise ValueError("Invalid archive")
        with tempfile.TemporaryDirectory(dir=target) as tmp:
            subprocess.run(['ditto','-x','-k',archive,tmp],check=True)
            out=Path(tmp)/stem
            for name,path in contents.items():
                if sha(out/name)!=sha(path):raise ValueError(name)
            if (out/'Инструкция.txt').read_bytes()!=guide:raise ValueError("Invalid guide")
            if doc=='mac':
                subprocess.run(['codesign','--verify','--strict',out/app],check=True)
                if not (out/app/'Contents/MacOS'/binary).stat().st_mode & 0o111: raise ValueError("Missing executable bit")
        sums.append(sha(archive)+'  '+archive.name)
    (target/'SHA256SUMS.txt').write_text('\n'.join(sums)+'\n',encoding='ascii')

if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    for arg in ('mac','exe','target','notices','sources'): parser.add_argument(arg,type=Path)
    package(**vars(parser.parse_args()))
