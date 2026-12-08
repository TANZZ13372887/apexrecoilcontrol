"""Read-only Steam game inspection and atomic trainer catalog update (Windows)."""
import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.request
import winreg
from pathlib import Path

from weapon_data import WEAPONS, build_catalog

APP_ID = "1172470"
PUBLIC_INFO = "https://api.steamcmd.net/v1/info/" + APP_ID
APP_DIR = Path(sys.executable).parent if getattr(sys, "frozen", False) else Path(__file__).resolve().parent
TIMING = ("Rounds", "Rps", "Burst", "BurstDelay", "HotBurstDelay", "HeatPerShot", "FullHeatBurstDelay",
          "ChargeTime", "MaxRps", "SpinUpSeconds")


def field(text, key):
    match = re.search(r'"' + re.escape(key) + r'"\s*"([^"]*)"', text, re.I)
    if not match:
        raise ValueError(f"Steam 清单缺少 {key}")
    return match[1]


def find_game():
    roots = []
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam") as handle:
            roots.append(Path(winreg.QueryValueEx(handle, "SteamPath")[0]))
    except OSError:
        pass
    roots.append(Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Steam")
    libraries = list(roots)
    for root in roots:
        file = root / "steamapps/libraryfolders.vdf"
        if file.is_file():
            locations = re.findall(r'"path"\s*"([^"]+)"', file.read_text(encoding="utf-8-sig"))
            libraries.extend(Path(s.replace("\\\\", "\\")) for s in locations)
    for root in libraries:
        manifest = root / "steamapps/appmanifest_1172470.acf"
        if manifest.is_file():
            game = manifest.parent / "common" / field(manifest.read_text(encoding="utf-8-sig"), "installdir")
            if (game / "gameversion.txt").is_file():
                return game
    raise ValueError("未找到 Apex。请将 Steam 的 Apex Legends 安装文件夹拖到 update.exe 上。")


def installed(game):
    manifest = game.parent.parent / "appmanifest_1172470.acf"
    info = manifest.read_text(encoding="utf-8-sig")
    if field(info, "appid") != APP_ID or field(info, "installdir").casefold() != game.name.casefold():
        raise ValueError("游戏目录与 Steam 清单不匹配")
    if field(info, "StateFlags") != "4" or field(info, "TargetBuildID") not in ("0", field(info, "buildid")):
        raise ValueError("Steam 正在更新或等待更新 Apex，完成后请重新运行。")
    return dict(steamBuild=field(info, "buildid"), gameVersion=(game/"gameversion.txt").read_text().strip(),
                build=(game/"build.txt").read_text().strip())


def public_build():
    request = urllib.request.Request(PUBLIC_INFO, headers={"User-Agent": "ApexTrace-Update/1", "Cache-Control": "no-cache"})
    with urllib.request.urlopen(request, timeout=15) as response:
        branch = json.load(response)["data"][APP_ID]["depots"]["branches"]["public"]
    value = str(branch["buildid"])
    if not value.isdigit():
        raise ValueError("Steam 公开构建号无效")
    return value


def sources(paks):
    # Include all patch generations, even when an update introduces a new one.
    files = {paks/"patch_master.rpak"}
    for name in ("common", "common_mp", "common_early"):
        files.add(paks/(name+".rpak"))
        files.update(paks.glob(name+"(*).rpak"))
    return {p.name: (p.stat().st_size, p.stat().st_mtime_ns) for p in files}


def extract(game, version, rsx, scratch):
    paks = game / "paks/Win64"
    command = [rsx, "-nogui", "-export", "-nocachedb", "--exporttypes", "wepn",
               "--exportdir", scratch/"export", *(paks/(name+".rpak") for name in ("common", "common_mp", "common_early"))]
    result = subprocess.run(command, cwd=scratch, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=240)
    if result.returncode:
        raise ValueError(f"武器资源导出失败（RSX {result.returncode}），可能需要新版解析器。")
    return build_catalog(scratch/"export/weapon", version)


def update(game, target, rsx, check=False, local=False):
    game = game.resolve()
    target = target.resolve()
    if target.is_relative_to(game):
        raise ValueError("请将练习器放在 Apex 安装目录外。")
    version = installed(game)
    print("本机 Apex", version["gameVersion"], "· Steam", version["steamBuild"], flush=True)
    # Check even if the previous profile already names this build.
    remote = None
    if not local:
        try:
            remote = public_build()
        except (OSError, ValueError, KeyError) as exc:
            raise ValueError("无法查询 Steam 公开构建，请联网重试。仅核对本机可使用 --local。") from exc
        print("Steam 公开构建", remote)
        if remote != version["steamBuild"]:
            print("请先在 Steam 更新 Apex。以下仅核对本机数据。", flush=True)
    snapshot = sources(game/"paks/Win64")
    with tempfile.TemporaryDirectory(prefix="trace-update-") as directory:
        profiles = extract(game, version, rsx, Path(directory))
    if installed(game) != version or sources(game/"paks/Win64") != snapshot:
        raise ValueError("核对期间游戏文件发生变化，请在 Steam 更新完成后重试。")
    try:
        old = json.loads(target.read_text(encoding="utf-8-sig"))
        by_id = {p["Id"]: p for p in old}
    except (ValueError, KeyError, TypeError, FileNotFoundError):
        old, by_id = None, {}
    for p in profiles:
        previous = by_id.pop(p["Id"], {})
        changes = []
        if previous.get("Points") != p["Points"]:
            changes.append("轨迹变化")
        if any(previous.get(k) != p[k] for k in TIMING):
            changes.append("射击参数变化")
        print(f"  {p['Name']} {p['Mode']}  {p['Rounds']}发  {'、'.join(changes) or '轨迹与节奏一致'}")
    for key in by_id:
        print("  移除旧配置", key)
    print(f"已核对 {len(WEAPONS)} 把枪、{len(profiles)} 个模式。")
    if remote and remote != version["steamBuild"]:
        print("当前游戏落后于公开版本，已保留原数据。")
        return 3
    if old != profiles and not check:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=target.parent, delete=False) as f:
            temp = Path(f.name)
            try:
                json.dump(profiles, f, indent=2, ensure_ascii=False, allow_nan=False)
                f.write("\n")
                f.flush()
                os.fsync(f.fileno())
            except BaseException:
                f.close()
                temp.unlink(missing_ok=True)
                raise
        try:
            os.replace(temp, target)
        finally:
            temp.unlink(missing_ok=True)
        print("已保存全部轨迹，重新打开练习器即可使用。")
    elif old != profiles:
        print("练习器有待更新数据。")
        return 2
    else:
        print("练习器数据与本机资源一致。")
    print("仅核对本机版本。" if local else "本机与 Steam 公开构建号一致。")
    return 0


def main():
    if not sys.stdout.isatty():
        sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="核对并更新练习器全部内置武器")
    parser.add_argument("game", nargs="?", type=Path, help="Apex Legends 安装目录")
    parser.add_argument("--check", action="store_true", help="只检查")
    parser.add_argument("--local", action="store_true", help="以已安装版本为准，离线核对")
    args = parser.parse_args()
    result = update(args.game or find_game(), APP_DIR/"data/weapons.json",
                    APP_DIR/"rsx/rsx_nogui.exe", args.check, args.local)
    return result


if __name__ == "__main__":
    try:
        code = main()
    except Exception as error:
        print("检查未完成：", error)
        code = 1
    if sys.stdin.isatty() and (len(sys.argv) == 1 or (len(sys.argv) == 2 and not sys.argv[1].startswith("-"))):
        input("按回车关闭。")
    sys.exit(code)
