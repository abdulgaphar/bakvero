"""Collects the licences of all shipped packages into one file. Fails when a licence is not on the reviewed list."""
import glob, json, os, re, sys
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__))); home = os.path.expanduser("~/.nuget/packages"); seen = {}
OK = {"MIT", "Apache-2.0", "PostgreSQL", "BSD-3-Clause", "BSD-2-Clause", "MS-PL"}
# Packages with their own licence file, read and accepted for redistribution inside an application.
REVIEWED = {"microsoft.sqlserver.dacfx", "microsoft.data.sqlclient.sni.runtime", "microsoft.sqlserver.types", "apache.arrow", "microsoft.data.sqlclient.sni", "avalonia.angle.windows.natives", "avalonia.buildservices",
            "microsoft.build", "microsoft.build.framework", "microsoft.build.utilities.core"}  # The last three: Microsoft .NET Library licence, https://dotnet.microsoft.com/en-us/dotnet_library_license.htm. End users must accept terms that protect Microsoft.
for proj in ("DbBackupService", "DbBackupApp"):
    for name in json.load(open(f"{root}/src/{proj}/obj/project.assets.json"))["libraries"]:
        pid, ver = name.lower().split("/"); d = f"{home}/{pid}/{ver}"; spec = open(glob.glob(d + "/*.nuspec")[0], encoding="utf-8-sig").read()
        g = lambda t: (re.search(rf"<{t}[^>]*>([^<]*)", spec) or [0, ""])[1].strip()
        seen[(pid, ver)] = (g("license"), g("licenseUrl"), g("copyright") or g("authors"), d)
bad = []; out = ["This product includes the following components.\n"]; texts = []
for (pid, ver), (lic, url, who, d) in sorted(seen.items()):
    if lic not in OK and pid not in REVIEWED and not re.fullmatch(r"(MIT|Apache-2.0)( (AND|OR) (MIT|Apache-2.0))*", lic): bad.append(f"{pid} {ver}: {lic or url}")
    out.append(f"{pid} {ver}\n  Licence: {lic or url}\n  {who}")
    for f in glob.glob(d + "/*") + glob.glob(d + "/notices/*"):
        if re.search(r"(?i)^(licen[sc]e|notice|third.?party)[^/]*\.(txt|md)$", os.path.basename(f)): texts.append(f"\n{'=' * 70}\n{pid} {ver}: {os.path.basename(f)}\n{'=' * 70}\n" + open(f, encoding="utf-8-sig", errors="replace").read())
if bad: sys.exit("Licences that nobody has reviewed:\n" + "\n".join(bad))
MIT = """MIT License: Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions: The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software. THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."""
apache = open("/usr/share/common-licenses/Apache-2.0").read() if os.path.exists("/usr/share/common-licenses/Apache-2.0") else "Apache License 2.0: https://www.apache.org/licenses/LICENSE-2.0"
out.append(".NET runtime and ASP.NET Core\n  Licence: MIT\n  Copyright (c) .NET Foundation and Contributors\n\nInter font\n  Licence: SIL Open Font License 1.1, https://openfontlicense.org\n  Copyright The Inter Project Authors")
print("\n\n".join(out + [MIT, apache]) + "\n".join(texts))
