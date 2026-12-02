"""Builds Paidscripts.cs, the one file MultiFunPlayer loads as a plugin.

  py build_plugin.py

MultiFunPlayer compiles each .cs file in its Plugins folder on its own, so the
plugin has to be a single file. This glues the shared C# library
(..\\csharp\\Paidscripts.Funlock) and PaidscriptsPlugin.part.cs together.
Edit those, not Paidscripts.cs.
"""

import re
from pathlib import Path

HERE = Path(__file__).resolve().parent
LIB = HERE.parent / "csharp" / "Paidscripts.Funlock"
PARTS = ["Curve25519.cs", "Funlock.cs", "DeviceKeyStore.cs", "PlayerData.cs", "Settings.cs", "PlayCounter.cs", "SiteClient.cs"]

# MultiFunPlayer only gives a plugin the assemblies it already has loaded,
# so name the ones this code needs ("//#r" lines are read by MultiFunPlayer).
REFS = ["System.Text.Json", "System.Runtime.Numerics", "System.Security.Cryptography",
        "System.IO.Compression", "System.Net.Http", "System.Net.Primitives", "System.Net.Sockets", "System.Runtime.InteropServices", "System.Memory"]

HEAD = """// Paidscripts plugin for MultiFunPlayer: plays locked (.funlock) scripts from memory.
// Put this file in MultiFunPlayer's "Plugins" folder. See players/README.md.
//
// Made by build_plugin.py from players/csharp/Paidscripts.Funlock and
// players/multifunplayer/PaidscriptsPlugin.part.cs. Edit those, not this file.
"""


def library_part(name):
    text = (LIB / name).read_text(encoding="utf-8")
    usings = re.findall(r"^using [^;]+;\s*$", text, re.M)
    text = re.sub(r"^using [^;]+;\s*\n", "", text, flags=re.M)
    # Usings go inside the namespace, so System.Text.Json wins over MultiFunPlayer's
    # Newtonsoft.Json there, and does not clash with it in the plugin class below.
    inner = "\n".join("    " + u.strip() for u in usings)
    text = text.replace("namespace Paidscripts.Funlock\n{\n", "namespace Paidscripts.Funlock\n{\n" + inner + "\n\n", 1)
    return f"// ===== {name} =====\n" + text.strip() + "\n"


# MultiFunPlayer 1.29.x looks for the plugin class with s.BaseList.Types on every class in the file,
# so a class with no base list crashes it ("Plugin compiler failed ... NullReferenceException").
# Give every class one: ": object". Static classes can't name a base, so they become sealed classes
# with only static members (same use, nothing else changes).
CLASS_LINE = re.compile(r"^(\s*)((?:(?:public|internal|private|protected|sealed|static|abstract|partial) )*)class (\w+(?:<[^>]*>)?)[ \t]*$", re.M)


def give_every_class_a_base(text):
    def fix(m):
        indent, mods, name = m.group(1), m.group(2), m.group(3)
        if "static " in mods:
            mods = mods.replace("static ", "")
            if "sealed " not in mods:
                mods = mods.replace("partial ", "sealed partial ") if "partial " in mods else mods + "sealed "
        return f"{indent}{mods}class {name} : object"
    return CLASS_LINE.sub(fix, text)


def main():
    part = (HERE / "PaidscriptsPlugin.part.cs").read_text(encoding="utf-8")
    version = re.search(r"plugin-version: (\d+)", part).group(1)
    out = [HEAD.rstrip("\n") + f"\n// plugin-version: {version}\n"]
    out += [f'//#r "{r}"' for r in REFS]
    out += [""]
    out += [library_part(p) for p in PARTS]
    out.append(part.strip() + "\n")
    text = "\n".join(out)
    text = give_every_class_a_base(text)
    if "—" in text:
        raise SystemExit("Found an em dash. Please reword it.")
    (HERE / "Paidscripts.cs").write_text(text, encoding="utf-8", newline="\r\n")
    print(f"Wrote {HERE / 'Paidscripts.cs'} ({len(text) // 1024} KB).")


if __name__ == "__main__":
    main()
