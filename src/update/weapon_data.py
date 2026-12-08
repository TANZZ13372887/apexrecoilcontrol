"""Build the trainer catalog from exported Apex weapon definitions."""
import hashlib
import math
import re


def parse_kv(path):
    text = path.read_text(encoding="utf-8-sig")
    tokens = [m.group(1) if m.group(1) is not None else m.group(2)
              for m in re.finditer(r'"((?:\\.|[^"\\])*)"|([{}])|//[^\r\n]*', text)
              if m.group(1) is not None or m.group(2) is not None]
    index = 0
    def block(nested=False):
        nonlocal index
        values = {}
        while index < len(tokens):
            key = tokens[index]; index += 1
            if key == "}":
                if not nested:
                    raise ValueError(f"Unexpected closing brace: {path}")
                return values
            value = tokens[index]; index += 1
            if value == "{":
                value = block(True)
            if key in values and values[key] != value and re.search(r"viewkick|ammo_clip|fire_rate|burst|charge_time|heat", key):
                raise ValueError(f"Duplicate key {key}: {path}")
            values[key] = value
        if nested:
            raise ValueError(f"Unclosed block: {path}")
        return values
    return block()


# (UI name, game asset, supported training modes and their modifiers)
WEAPONS = {
    "r99": ("R-99 冲锋枪", "r97", [("", "", "")]),
    "car": ("C.A.R. 冲锋枪", "car", [("", "", "")]),
    "prowler": ("猎兽冲锋枪", "pdw", [("", "五连发", "")]),
    "nemesis": ("复仇女神", "nemesis", [("", "冷态起步 · 蓄能加速", ""), ("_full_energy", "满能量", "fully_heated")]),
    "flatline": ("VK-47 平行步枪", "vinson", [("", "", "")]),
    "havoc": ("哈沃克步枪", "energy_ar", [("", "标准蓄力", ""), ("_turbocharger", "涡轮增压", "hopup_turbocharger")]),
    "devotion": ("专注轻机枪", "esaw", [("", "标准加速", ""), ("_turbocharger", "涡轮增压", "hopup_turbocharger")]),
    "spitfire": ("喷火轻机枪", "lmg", [("", "", "")]),
    "r301": ("R-301 卡宾枪", "rspn101", [("", "", "")]),
    "hemlok": ("汉洛连发步枪", "hemlok", [("", "三连发 · 按住连续发射", "")]),
}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def modifier(base, value):
    if value.startswith("++"):
        return base + float(value[2:])
    if value.startswith("--"):
        return base - float(value[2:])
    if value.startswith("*"):
        return base * float(value[1:])
    return float(value)


def profile(key, name, suffix, mode, mod, weapon, patterns, source):
    values = dict(weapon)
    mods = weapon["Mods"]
    if mod:
        values.update(mods[mod])
    base_mag = int(weapon["ammo_clip_size"])
    capacities = {k: modifier(base_mag, v["ammo_clip_size"]) for k, v in mods.items()
                  if (k == "corrupted_mag" or re.fullmatch(r"(bullets|highcal|energy)_mag_l[1-4]", k))
                  and isinstance(v, dict) and "ammo_clip_size" in v}
    if any(not n.is_integer() for n in capacities.values()):
        raise ValueError(f"{name} 弹匣容量必须是整数")
    capacities = {k: int(v) for k, v in capacities.items()}
    mag = max(capacities, key=capacities.get)
    rounds = int(capacities[mag])
    if rounds != capacities[mag] or not 1 <= rounds <= 300:
        raise ValueError(f"{name} 弹匣容量超出范围")
    if any(k.startswith(("viewkick_", "fire_rate", "burst_fire", "charge_time", "heat_")) for k in mods[mag]):
        raise ValueError(f"{name} 出现影响轨迹或节奏的新弹匣修正，需要适配")
    pattern_name = values["viewkick_pattern"]
    pattern = patterns[pattern_name]
    count = sum(k.startswith("bullet_") for k in pattern)
    increments = [list(map(float, pattern[f"bullet_{i}"].split())) for i in range(count)]
    loop = int(pattern["loop_offset"])
    if not 0 <= loop < count or any(len(row) != 4 or not all(map(math.isfinite, row)) for row in increments):
        raise ValueError(f"{name} 后坐力表格式有变")
    for field in ("firstshot", "min", "max"):
        if float(values[f"viewkick_scale_{field}_ads"]) != 1:
            raise ValueError(f"{name} 开镜缩放模型需要适配")
    pitch = float(values["viewkick_pitch_base"])
    yaw = float(values["viewkick_yaw_base"])
    points = [dict(X=0.0, Y=0.0)]
    for shot in range(rounds):
        row = increments[shot if shot < count else loop + (shot-count) % (count-loop)]
        x = round(points[-1]["X"] - yaw * row[0], 7)
        y = round(points[-1]["Y"] - pitch * row[1], 7)
        if not (abs(x) <= 85 and abs(y) <= 85):
            raise ValueError(f"{name} 超出练习画布的角度范围")
        points.append(dict(X=x, Y=y))
    burst = int(values.get("burst_fire_count", 0))
    expected = {"hemlok": 3, "prowler": 5, "nemesis": 4}.get(key, 0)
    if burst != expected:
        raise ValueError(f"{name} 射击模式有变，需要适配")
    delay = hot = float(values.get("burst_fire_delay", 0))
    heat, full = 0.0, -1.0
    if key == "nemesis" and not mod:
        if values["heat_mod_var0"] != "burst_fire_delay":
            raise ValueError("复仇女神蓄能参数有变")
        delay = float(values["heat_mod_var0_start"])
        hot = float(values["heat_mod_var0_end"])
        heat = float(values["heat_per_bullet"])
        full = float(mods["fully_heated"]["burst_fire_delay"])
    rps = float(values["fire_rate"])
    charge = float(values.get("charge_time", 0))
    spin = float(values.get("fire_rate_max_time_speedup", 0))
    top = float(values.get("fire_rate_max", 0))
    if not (0 < rps <= 100 and 0 <= top <= 100 and 0 <= spin <= 10 and
            (not spin or top >= rps) and 0 <= charge <= 10 and 0 <= delay <= 5 and
            0 <= hot <= 5 and 0 <= heat <= 1 and -1 <= full <= 5):
        raise ValueError(f"{name} 节奏参数超出练习器支持范围")
    estimated = count + 1 if rounds > count else 0
    note = "开镜基础补偿轨迹。随机散布、移动与视角回弹尚未逐发实测。"
    if estimated:
        note += f"第{estimated}–{rounds}发为按 loop_offset={loop} 延续的近似尾段。"
    if key == "hemlok":
        note += "枪声沿用旧版提取音源。"
    audit = dict(source, pattern=pattern_name, sourceShotCount=count, loopOffset=loop,
                 increments=increments, pitchBase=pitch, yawBase=yaw, baseMagazine=base_mag,
                 magazineCapacities=capacities, magazine=mag, rounds=rounds, fireRate=rps,
                 chargeTime=charge, appliedMods=([mod] if mod else []) + [mag])
    return dict(Id=key+suffix, SoundKey=key, Name=name, Mode=mode, Rounds=rounds, Points=points,
                Version=source["gameVersion"]+" · Steam "+source["steamBuild"],
                Source=f"data/weapons.json · {source['weaponAsset']} / {pattern_name}",
                Note=note, MagazineLabel="溢出弹匣（最大容量）" if mag == "corrupted_mag" else f"最大弹匣（{mag}）",
                MagazineSource=mag, EstimatedFromShot=estimated, Rps=rps, ChargeTime=charge,
                MaxRps=top, SpinUpSeconds=spin, Burst=burst, BurstDelay=delay, HotBurstDelay=hot,
                HeatPerShot=heat, FullHeatBurstDelay=full, Audit=audit)


def build_catalog(folder, version):
    pattern_file = folder / "viewkick_patterns.txt"
    patterns = parse_kv(pattern_file)["WeaponViewkickPatterns"]
    pattern_hash = digest(pattern_file)
    profiles = []
    for key, (name, asset, modes) in WEAPONS.items():
        weapon_file = folder / f"mp_weapon_{asset}.txt"
        weapon = parse_kv(weapon_file)["WeaponData"]
        source = dict(version, weaponAsset=weapon_file.stem, weaponExportSha256=digest(weapon_file),
                      patternExportSha256=pattern_hash)
        for suffix, mode, mod in modes:
            profiles.append(profile(key, name, suffix, mode, mod, weapon, patterns, source))
    return profiles
