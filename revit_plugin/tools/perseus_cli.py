"""Client for the Perseus developer CLI (plugin devcli/DevCliServer.cs) in a running Revit.

Turn it on per machine: create an empty file %AppData%\\ProjectPerseus\\devcli.enabled, then start Revit.

    python perseus_cli.py ping
    python perseus_cli.py docs
    python perseus_cli.py newlocal central=C:\\x\\central.rvt local=C:\\x\\A.rvt
    python perseus_cli.py move doc=A count=3 mm=10
    python perseus_cli.py sync doc=A comment=test
    python perseus_cli.py diff doc=A from=<version guid>
    python perseus_cli.py --pid 1234 ...          pick a Revit when several run
    python perseus_cli.py --answer TaskDialog_X=1001 ...  answer a Revit dialog shown during the command

key=value arguments: true / false / numbers are converted, everything else is text. Prints the JSON response;
exit code 1 when the command failed.
"""
import glob
import json
import os
import sys


def _instances():
    folder = os.path.join(os.environ['APPDATA'], 'ProjectPerseus', 'devcli')
    out = []
    for path in glob.glob(os.path.join(folder, '*.json')):
        try:
            with open(path, encoding='utf-8') as f:
                info = json.load(f)
        except (OSError, ValueError):
            continue
        if _alive(info['pid']):   # never probe the pipe itself: that takes the server's only connection
            out.append(info)
    return out


def _alive(pid):
    import ctypes
    k = ctypes.windll.kernel32
    h = k.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not h:
        return False
    code = ctypes.c_ulong()
    k.GetExitCodeProcess(h, ctypes.byref(code))
    k.CloseHandle(h)
    return code.value == 259  # STILL_ACTIVE


def _value(text):
    low = text.lower()
    if low in ('true', 'false'):
        return low == 'true'
    for cast in (int, float):
        try:
            return cast(text)
        except ValueError:
            pass
    return text


def call(cmd, args=None, pid=None, answer=None, timeout=900):
    """Send one command, return the parsed response (dict with ok / result / error / dialogs)."""
    found = [i for i in _instances() if pid is None or i['pid'] == pid]
    if not found:
        raise SystemExit('No Revit with the Perseus dev CLI is running (is %APPDATA%\\ProjectPerseus\\devcli.enabled there?)')
    if len(found) > 1:
        raise SystemExit('Several Revits run the dev CLI, pass --pid: ' + ', '.join(str(i['pid']) for i in found))
    info = found[0]
    body = {'token': info['token'], 'cmd': cmd, 'args': args or {}, 'timeout': timeout}
    if answer:
        body['answer'] = answer
    with open(r'\\.\pipe\%s' % info['pipe'], 'r+b', buffering=0) as pipe:
        pipe.write((json.dumps(body) + '\n').encode('utf-8'))
        data = b''
        while not data.endswith(b'\n'):
            chunk = pipe.read(65536)
            if not chunk:
                break
            data += chunk
    return json.loads(data.decode('utf-8'))


def main(argv):
    pid, answer, rest = None, {}, []
    i = 0
    while i < len(argv):
        if argv[i] == '--pid':
            pid = int(argv[i + 1]); i += 2
        elif argv[i] == '--answer':
            k, v = argv[i + 1].split('=', 1); answer[k] = int(v); i += 2
        else:
            rest.append(argv[i]); i += 1
    if not rest:
        print(__doc__)
        return 2
    args = {}
    for a in rest[1:]:
        k, _, v = a.partition('=')
        args[k] = _value(v)
    resp = call(rest[0], args, pid=pid, answer=answer or None)
    print(json.dumps(resp, indent=2))
    return 0 if resp.get('ok') else 1


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
