#!/bin/bash
# 試験環境の Asterisk の設定を、VM に入れる（Mac で動かす）。
#   lab/asterisk/<役割>/ のひな形の @@名前@@ を、拠点ごとの値と lab/secrets.env のパスワードで埋め、
#   VM の /etc/asterisk に書いて Asterisk を再起動する。
# 使い方:
#   lab/deploy.sh            全部（通信網 → HGW → PBX の順）
#   lab/deploy.sh pbx-a      1 台だけ（pbx-a・hgw-a・net・hgw-b・pbx-b）
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
key=${LAB_SSH_KEY:-$HOME/.ssh/asterisk_lab_ed25519}
[ -f "$here/secrets.env" ] || { echo "lab/secrets.env がありません" >&2; exit 1; }

# パスワードを埋めた設定を置く一時フォルダ。途中で失敗して終わっても消す（deploy の local は、終わるときにはもう見えない）。
tmp_out=
cleanup() { [ -z "$tmp_out" ] || rm -rf "$tmp_out"; tmp_out=; }
trap cleanup EXIT

ssh_vm() { ssh -o BatchMode=yes -o ConnectTimeout=5 -i "$key" -p "$1" labadmin@127.0.0.1 "${@:2}"; }

# 拠点ごとの値（KEY=VALUE を空白区切りで）。
site_values() {
  case $1 in
    pbx-a) echo "PORT=2201 ROLE=pbx SITE=A SITE_LOWER=a PBX_LAN=192.168.101.10 HGW_LAN=192.168.101.1 \
OFFICE_NUMBER=0300001111 OTHER_NUMBER=0600002222 FIRST=201 COUNT=3 EXT_PATTERN=_2XX HGW_EXT3_PASS=%HGW_A_EXT3_PASS" ;;
    pbx-b) echo "PORT=2205 ROLE=pbx SITE=B SITE_LOWER=b PBX_LAN=192.168.102.10 HGW_LAN=192.168.102.1 \
OFFICE_NUMBER=0600002222 OTHER_NUMBER=0300001111 FIRST=301 COUNT=3 EXT_PATTERN=_3XX HGW_EXT3_PASS=%HGW_B_EXT3_PASS" ;;
    hgw-a) echo "PORT=2202 ROLE=hgw SITE=A SITE_LOWER=a HGW_LAN=192.168.101.1 HGW_WAN=10.100.0.11 \
OFFICE_NUMBER=0300001111 HGW_EXT3_PASS=%HGW_A_EXT3_PASS NGN_PASS=%HGW_A_NGN_PASS" ;;
    hgw-b) echo "PORT=2204 ROLE=hgw SITE=B SITE_LOWER=b HGW_LAN=192.168.102.1 HGW_WAN=10.100.0.12 \
OFFICE_NUMBER=0600002222 HGW_EXT3_PASS=%HGW_B_EXT3_PASS NGN_PASS=%HGW_B_NGN_PASS" ;;
    net) echo "PORT=2203 ROLE=net" ;;
    *) echo "知らない VM: $1（pbx-a・hgw-a・net・hgw-b・pbx-b）" >&2; return 1 ;;
  esac
}

deploy() {
  local name=$1 values port role out
  values=$(site_values "$name")
  port=$(echo "$values" | tr ' ' '\n' | sed -n 's/^PORT=//p')
  role=$(echo "$values" | tr ' ' '\n' | sed -n 's/^ROLE=//p')
  out=$(mktemp -d)
  tmp_out=$out

  # ひな形を埋める（パスワードは画面に出さない）。
  python3 - "$here" "$role" "$out" "$values" <<'PY'
import os, re, sys
here, role, out, values = sys.argv[1:5]
secrets = {}
for line in open(os.path.join(here, "secrets.env"), encoding="utf-8"):
    line = line.strip()
    if line and not line.startswith("#") and "=" in line:
        k, v = line.split("=", 1)
        secrets[k] = v
v = {}
for item in values.split():
    k, val = item.split("=", 1)
    v[k] = secrets[val[1:]] if val.startswith("%") else val

def endpoint(number, password, template, aor_template, label):
    return (f"; {label}\n"
            f"[{number}]({template})\nauth={number}\naors={number}\ncallerid=\"{label}\" <{number}>\n\n"
            f"[{number}]\ntype=auth\nauth_type=userpass\nusername={number}\npassword={password}\n\n"
            f"[{number}]({aor_template})\n\n")

if role == "pbx":
    first, count = int(v["FIRST"]), int(v["COUNT"])
    phones = [str(first + i) for i in range(count)]
    v["PHONES_TEXT"] = f"{phones[0]}〜{phones[-1]}"
    v["ALL_PHONES"] = "&".join(f"PJSIP/{p}" for p in phones)
    v["PHONE_ENDPOINTS"] = "".join(endpoint(p, secrets[f"EXT{p}_PASS"], "phone", "phone-aor", f"電話機 {p}") for p in phones)
if role == "net":
    subs = [("0300001111", "HGW_A_NGN_PASS", "拠点 A の HGW"), ("0600002222", "HGW_B_NGN_PASS", "拠点 B の HGW"),
            ("09000000001", "PSTN_09000000001_PASS", "外の携帯役 1"), ("09000000002", "PSTN_09000000002_PASS", "外の携帯役 2"),
            ("0300002222", "PSTN_0300002222_PASS", "外の固定電話役")]
    v["SUBSCRIBERS"] = "".join(endpoint(n, secrets[k], "subscriber", "subscriber-aor", label) for n, k, label in subs)

src = os.path.join(here, "asterisk", role)
for name in os.listdir(src):
    text = open(os.path.join(src, name), encoding="utf-8").read()
    def fill(m):
        key = m.group(1)
        if key not in v:
            sys.exit(f"{role}/{name}: @@{key}@@ の値がない")
        return v[key]
    # 名前には数字も入る（HGW_EXT3_PASS など。2026-12-21 のレビュー。前は [A-Z_]+ で数字を拾えず、印のままパスワードになっていた）。
    text = re.sub(r"@@([A-Z0-9_]+)@@", fill, text)
    if "@@" in text:
        sys.exit(f"{role}/{name}: 置き換えられなかった @@…@@ が残っている")
    open(os.path.join(out, name), "w", encoding="utf-8").write(text)
PY

  echo "== ${name}（ポート ${port}）"
  for f in "$out"/*; do
    ssh_vm "$port" "sudo install -o asterisk -g asterisk -m 640 /dev/stdin /etc/asterisk/$(basename "$f")" < "$f"
    echo "   /etc/asterisk/$(basename "$f")"
  done
  if [ "$role" = net ]; then
    ssh_vm "$port" "sudo install -m 755 /dev/stdin /usr/local/bin/call-in" < "$here/net/call-in"
    echo "   /usr/local/bin/call-in"
  fi
  ssh_vm "$port" "sudo systemctl restart asterisk && sleep 3 && sudo asterisk -rx 'core show version' >/dev/null && echo '   Asterisk を再起動した'"
  cleanup
}

if [ $# -eq 0 ]; then
  set -- net hgw-a hgw-b pbx-a pbx-b
fi
for n in "$@"; do deploy "$n"; done
