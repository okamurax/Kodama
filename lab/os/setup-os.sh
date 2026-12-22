#!/bin/bash
# 試験環境の Ubuntu VM の OS を設定する（VM の上で root として動かす）。
#   ホスト名・IP アドレス・経路、HGW ならルーター（転送と NAT）。
# 使い方（Mac から）:
#   ssh -i ~/.ssh/asterisk_lab_ed25519 -p 2203 labadmin@127.0.0.1 'sudo bash -s' -- <引数> < lab/os/setup-os.sh
# 引数:
#   <ホスト名> <役割: pbx|hgw|net> <管理用の口の MAC> <管理用の IP>
#   [<LAN の口の MAC> <LAN の IP/長さ>] [<WAN の口の MAC> <WAN の IP/長さ>] [<既定の経路の行き先>]
#   既定の経路を省くと、管理用の口（Parallels の Shared。10.211.55.1）にする。
# 複製した VM なら、machine-id と SSH のホスト鍵も作り直す（--fresh を最後に付ける）。
set -euo pipefail

HOST=$1 ROLE=$2 MGMT_MAC=$3 MGMT_IP=$4
shift 4
LAN_MAC= LAN_IP= WAN_MAC= WAN_IP= GATEWAY= FRESH=
case $ROLE in
  pbx) LAN_MAC=$1 LAN_IP=$2; shift 2 ;;
  hgw) LAN_MAC=$1 LAN_IP=$2 WAN_MAC=$3 WAN_IP=$4; shift 4 ;;
  net) WAN_MAC=$1 WAN_IP=$2; shift 2 ;;
  *) echo "役割は pbx・hgw・net のどれか" >&2; exit 1 ;;
esac
for a in "$@"; do
  if [ "$a" = --fresh ]; then FRESH=1; else GATEWAY=$a; fi
done

mac() { echo "$1" | sed -E 's/(..)(..)(..)(..)(..)(..)/\1:\2:\3:\4:\5:\6/' | tr 'A-F' 'a-f'; }

backup=/root/lab-backup-$(date +%Y%m%d-%H%M%S)
mkdir -p "$backup"
cp -a /etc/netplan "$backup/" 2>/dev/null || true
cp -a /etc/asterisk "$backup/" 2>/dev/null || true

# ---- ホスト名 ----
hostnamectl set-hostname "$HOST"
sed -i -E "s/^127\.0\.1\.1\s.*/127.0.1.1 $HOST/" /etc/hosts
grep -q "^127.0.1.1 " /etc/hosts || echo "127.0.1.1 $HOST" >> /etc/hosts

# ---- 複製した VM: machine-id と SSH のホスト鍵を作り直す ----
if [ -n "$FRESH" ]; then
  rm -f /etc/machine-id /var/lib/dbus/machine-id
  systemd-machine-id-setup >/dev/null
  rm -f /etc/ssh/ssh_host_*
  ssh-keygen -A >/dev/null
fi

# ---- IP アドレスと経路（netplan） ----
# 口の名前は、MAC で見分けて mgmt0（管理用）・lan0（LAN 側）・wan0（通信網側）に付け替える。
default_via=${GATEWAY:-10.211.55.1}
{
  echo "# 試験環境（Kodama/lab/os/setup-os.sh が書いた）。"
  echo "network:"
  echo "  version: 2"
  echo "  ethernets:"
  echo "    mgmt0:   # 管理用（Parallels の Shared。SSH と apt だけに使う）"
  echo "      match: {macaddress: \"$(mac "$MGMT_MAC")\"}"
  echo "      set-name: mgmt0"
  echo "      addresses: [\"$MGMT_IP/24\"]"
  echo "      nameservers: {addresses: [10.211.55.1]}"
  echo "      dhcp4: false"
  echo "      dhcp6: false"
  if [ "$default_via" = 10.211.55.1 ]; then
    echo "      routes: [{to: default, via: 10.211.55.1}]"
  fi
  if [ -n "$LAN_MAC" ]; then
    echo "    lan0:    # 拠点の LAN 側"
    echo "      match: {macaddress: \"$(mac "$LAN_MAC")\"}"
    echo "      set-name: lan0"
    echo "      addresses: [\"$LAN_IP\"]"
    echo "      dhcp4: false"
    echo "      dhcp6: false"
    if [ "$default_via" != 10.211.55.1 ]; then
      echo "      routes: [{to: default, via: $default_via}]   # 外へは HGW を通る（本物の PBX と同じ）"
    fi
  fi
  if [ -n "$WAN_MAC" ]; then
    echo "    wan0:    # 通信網側"
    echo "      match: {macaddress: \"$(mac "$WAN_MAC")\"}"
    echo "      set-name: wan0"
    echo "      addresses: [\"$WAN_IP\"]"
    echo "      dhcp4: false"
    echo "      dhcp6: false"
  fi
} > /etc/netplan/50-lab.yaml.new
rm -f /etc/netplan/*.yaml
mv /etc/netplan/50-lab.yaml.new /etc/netplan/50-lab.yaml
chmod 600 /etc/netplan/50-lab.yaml

# ---- 同じ Host-Only の上に網を IP の範囲で分けているので、ARP は自分の口のアドレスにだけ答える ----
cat > /etc/sysctl.d/90-lab.conf <<'EOF'
# 試験環境: LAN・通信網は同じ Host-Only（L2）の上に IP の範囲だけ分けて作っている。
# よその口のアドレスの ARP に答えないようにする（答えると、網をまたいで直接届いてしまう）。
net.ipv4.conf.all.arp_ignore = 1
net.ipv4.conf.all.arp_announce = 2
EOF

# ---- HGW: ルーター（LAN → 通信網の転送と NAT。通信網から LAN へは、返事のほかは通さない） ----
if [ "$ROLE" = hgw ]; then
  echo "net.ipv4.ip_forward = 1" >> /etc/sysctl.d/90-lab.conf
  cat > /etc/nftables.conf <<'EOF'
#!/usr/sbin/nft -f
# 試験環境の HGW（Kodama/lab/os/setup-os.sh が書いた）。家庭用ルーターと同じふるまい:
#   LAN（lan0）から外（wan0・mgmt0）へは通し、送り元を HGW のアドレスに変える（NAT。IP マスカレード）。
#   外から LAN へは、LAN から始めたやり取りの返事だけ通す。
# 電話（SIP と RTP）は NAT を通らない。HGW の Asterisk が LAN 側と通信網側で別々に話す（B2BUA）。
flush ruleset
table ip lab {
  chain forward {
    type filter hook forward priority 0; policy drop;
    ct state established,related accept
    iifname "lan0" accept
  }
  chain postrouting {
    type nat hook postrouting priority 100;
    iifname "lan0" oifname { "wan0", "mgmt0" } masquerade
  }
}
EOF
  systemctl enable nftables >/dev/null 2>&1
fi

echo "設定した: $HOST（$ROLE）。控え: $backup"
echo "再起動すると、新しいアドレスになる。"
