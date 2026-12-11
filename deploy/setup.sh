#!/bin/bash
# jkcnsl-cache セットアップスクリプト（Ubuntu 24.04 向け・root で実行）
#
# 使用方法:
#   ws モード（LAN 向け・nginx 不要）:
#     sudo ./setup.sh --mode ws [--port 5000] [--status-port 5001]
#
#   wss モード（インターネット公開・nginx + Let's Encrypt）:
#     sudo ./setup.sh --mode wss --domain your-domain.example.com [--email admin@example.com] [--port 5000] [--status-port 5001]
#
# このスクリプトは jkcnsl-cache.csproj と同じフォルダ、または
# プロジェクトルート直下の deploy/ フォルダから実行できます。
#
# 何度実行しても構いません。2回目以降は
#   - appsettings.json は上書きせず、BindAddress / MainPort / StatusPort / PublicBaseUrl だけを書き換えます
#   - local/（DB・ローカル設定）はそのまま残します
#   - 証明書が既にあれば取り直しません

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [[ $EUID -ne 0 ]]; then
    echo "エラー: root で実行してください（sudo ./setup.sh ...）" >&2
    exit 1
fi

# --- .csproj の場所を自動検出 ---
if [ -f "$SCRIPT_DIR/jkcnsl-cache.csproj" ]; then
    PROJECT_CSPROJ="$SCRIPT_DIR/jkcnsl-cache.csproj"
elif [ -f "$SCRIPT_DIR/../jkcnsl-cache/jkcnsl-cache.csproj" ]; then
    PROJECT_CSPROJ="$SCRIPT_DIR/../jkcnsl-cache/jkcnsl-cache.csproj"
else
    echo "エラー: jkcnsl-cache.csproj が見つかりません" >&2
    exit 1
fi

# --- deploy ファイルの場所を自動検出 ---
if [ -f "$SCRIPT_DIR/jkcnsl-cache.service" ]; then
    DEPLOY_DIR="$SCRIPT_DIR"
elif [ -f "$SCRIPT_DIR/deploy/jkcnsl-cache.service" ]; then
    DEPLOY_DIR="$SCRIPT_DIR/deploy"
elif [ -f "$SCRIPT_DIR/../deploy/jkcnsl-cache.service" ]; then
    DEPLOY_DIR="$SCRIPT_DIR/../deploy"
else
    echo "エラー: jkcnsl-cache.service が見つかりません" >&2
    exit 1
fi

MODE=""
DOMAIN=""
EMAIL="admin@example.com"
PORT="5000"
STATUS_PORT="5001"
APP_DIR="/opt/jkcnsl-cache"
ACME_ROOT="/var/www/jkcnsl-acme"
SERVICE_USER="jkcnsl"

usage() {
    sed -n '4,9p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

# --- 引数パース ---
while [[ $# -gt 0 ]]; do
    case "$1" in
        --mode|--domain|--email|--port|--status-port)
            if [[ $# -lt 2 || "$2" == --* ]]; then
                echo "エラー: $1 には値が必要です" >&2
                usage >&2
                exit 1
            fi
            case "$1" in
                --mode)        MODE="$2" ;;
                --domain)      DOMAIN="$2" ;;
                --email)       EMAIL="$2" ;;
                --port)        PORT="$2" ;;
                --status-port) STATUS_PORT="$2" ;;
            esac
            shift 2 ;;
        -h|--help) usage; exit 0 ;;
        *) echo "不明なオプション: $1" >&2; usage >&2; exit 1 ;;
    esac
done

if [[ "$MODE" != "ws" && "$MODE" != "wss" ]]; then
    echo "エラー: --mode ws または --mode wss を指定してください" >&2
    exit 1
fi
if [[ "$MODE" == "wss" && -z "$DOMAIN" ]]; then
    echo "エラー: wss モードでは --domain が必要です" >&2
    exit 1
fi
# sed の置換文字列やファイル名に使うので、ドメインとメールアドレスは使える文字を絞る
if [[ -n "$DOMAIN" && ! "$DOMAIN" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]]; then
    echo "エラー: --domain の形式が正しくありません: $DOMAIN" >&2
    exit 1
fi
if [[ ! "$EMAIL" =~ ^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+$ ]]; then
    echo "エラー: --email の形式が正しくありません: $EMAIL" >&2
    exit 1
fi
for p in "$PORT" "$STATUS_PORT"; do
    if [[ ! "$p" =~ ^[1-9][0-9]*$ ]] || (( 10#$p < 1 || 10#$p > 65535 )); then
        echo "エラー: ポート番号が正しくありません: $p" >&2
        exit 1
    fi
done
if [[ "$PORT" == "$STATUS_PORT" ]]; then
    echo "エラー: --port と --status-port に同じポートは指定できません: $PORT" >&2
    exit 1
fi
if [[ "$MODE" == "wss" && ! -f "$DEPLOY_DIR/nginx.conf" ]]; then
    echo "エラー: nginx.conf が見つかりません ($DEPLOY_DIR)" >&2
    exit 1
fi

echo "モード: $MODE"
echo "プロジェクト: $PROJECT_CSPROJ"
echo "deploy ディレクトリ: $DEPLOY_DIR"

export DEBIAN_FRONTEND=noninteractive

install_dotnet_sdk() {
    # サーバーは .NET 10 向け。8.x など別の版だけが入っている環境では 10.0 を追加で入れる
    if command -v dotnet &>/dev/null && dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
        echo ".NET SDK 10.x は既にインストール済みです"
        return
    fi

    echo ".NET SDK 10.0 を APT からインストールします"
    apt-get update
    if apt-get install -y dotnet-sdk-10.0; then
        return
    fi

    echo "APT で dotnet-sdk-10.0 が見つからないため dotnet-install.sh にフォールバックします"
    apt-get install -y ca-certificates curl
    local installer
    installer="$(mktemp)"
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
    mkdir -p /opt/dotnet
    bash "$installer" --channel 10.0 --install-dir /opt/dotnet
    rm -f "$installer"
    ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
    export DOTNET_ROOT=/opt/dotnet
    export PATH="/opt/dotnet:$PATH"
    dotnet --info
}

# --- 1. パッケージインストール ---
apt-get update
if [[ "$MODE" == "wss" ]]; then
    apt-get install -y ca-certificates curl nginx certbot
else
    apt-get install -y ca-certificates curl
fi
install_dotnet_sdk

# --- 2. 実行ユーザー作成 ---
if ! id "$SERVICE_USER" &>/dev/null; then
    useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$SERVICE_USER"
fi

# --- 3. Node.js インストール（NodeSource）---
if ! command -v node &>/dev/null; then
    curl -fsSL https://deb.nodesource.com/setup_lts.x | bash -
    apt-get install -y nodejs
fi

# --- 3b. frontend build ---
# npm ci と build は別の行にする（set -e は「a && b」の a の失敗では止まらないため）
PROJECT_DIR="$(dirname "$PROJECT_CSPROJ")"
CLIENT_DIR="$PROJECT_DIR/client"
if [ -d "$CLIENT_DIR" ]; then
    pushd "$CLIENT_DIR" > /dev/null
    npm ci
    npm run build
    popd > /dev/null
fi

# --- 4. ビルドして配置 ---
PUBLISH_DIR="$(mktemp -d /tmp/jkcnsl-cache-publish.XXXXXX)"
trap 'rm -rf "$PUBLISH_DIR"' EXIT

dotnet publish "$PROJECT_CSPROJ" \
    -c Release -r linux-x64 \
    --self-contained true \
    /p:PublishSingleFile=true \
    /p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$PUBLISH_DIR"

# 本体・wwwroot は root 所有にして、サービス（jkcnsl）からは書き換えられないようにする。
# サービスが書き込むのは local/（DB・ローカル設定）と .extract/（単一ファイルの展開先）だけ
install -d -o root -g root -m 755 "$APP_DIR"
chown root:root "$APP_DIR"
install -o root -g root -m 755 "$PUBLISH_DIR/jkcnsl-cache" "$APP_DIR/jkcnsl-cache"
if [ -d "$PUBLISH_DIR/wwwroot" ]; then
    rm -rf "$APP_DIR/wwwroot"
    cp -r "$PUBLISH_DIR/wwwroot" "$APP_DIR/wwwroot"
    chown -R root:root "$APP_DIR/wwwroot"
    chmod -R u=rwX,go=rX "$APP_DIR/wwwroot"
fi

if [ -f "$APP_DIR/appsettings.json" ]; then
    echo "既存の appsettings.json を保持します（接続先・ポートの項目だけ更新します）"
else
    install -o root -g "$SERVICE_USER" -m 640 "$PUBLISH_DIR/appsettings.json" "$APP_DIR/appsettings.json"
fi

install -d -o "$SERVICE_USER" -g "$SERVICE_USER" -m 750 "$APP_DIR/local" "$APP_DIR/.extract"
# 以前の版は全体を jkcnsl 所有にしていたので、local/ の中身の所有者だけはそろえておく
chown -R "$SERVICE_USER:$SERVICE_USER" "$APP_DIR/local" "$APP_DIR/.extract"

# --- 5. appsettings.json の各種設定を更新 ---
if [[ "$MODE" == "wss" ]]; then
    BIND_ADDR="127.0.0.1"
    PUBLIC_URL="wss://$DOMAIN"
else
    BIND_ADDR="0.0.0.0"
    LAN_IP="$(hostname -I 2>/dev/null | tr ' ' '\n' | grep -E '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$' | head -n1 || true)"
    if [[ -z "$LAN_IP" ]]; then
        LAN_IP="$(hostname -I 2>/dev/null | awk '{print $1}' || true)"
    fi
    LAN_IP="${LAN_IP:-127.0.0.1}"
    if [[ "$LAN_IP" == *:* ]]; then
        PUBLIC_URL="ws://[$LAN_IP]:$PORT"
    else
        PUBLIC_URL="ws://$LAN_IP:$PORT"
    fi
fi

# API キーなどを含むので、一時的に world-readable にならないよう umask 027 で一時ファイル経由置換する
(
    umask 027
    tmp_cfg="$(mktemp "$APP_DIR/appsettings.json.XXXXXX")"
    sed \
        -e "s|\"BindAddress\": \"[^\"]*\"|\"BindAddress\": \"$BIND_ADDR\"|" \
        -e "s|\"MainPort\": [0-9]*|\"MainPort\": $PORT|" \
        -e "s|\"StatusPort\": [0-9]*|\"StatusPort\": $STATUS_PORT|" \
        -e "s|\"PublicBaseUrl\": \"[^\"]*\"|\"PublicBaseUrl\": \"$PUBLIC_URL\"|" \
        "$APP_DIR/appsettings.json" > "$tmp_cfg"
    chown root:"$SERVICE_USER" "$tmp_cfg"
    chmod 640 "$tmp_cfg"
    mv "$tmp_cfg" "$APP_DIR/appsettings.json"
)

# --- 6. systemd サービス登録 ---
install -o root -g root -m 644 "$DEPLOY_DIR/jkcnsl-cache.service" /etc/systemd/system/jkcnsl-cache.service

systemctl daemon-reload
systemctl enable jkcnsl-cache
systemctl restart jkcnsl-cache

# --- 7. nginx 設定・TLS 証明書（wss モードのみ）---
if [[ "$MODE" == "wss" ]]; then
    SITE_FILE="/etc/nginx/sites-available/$DOMAIN"
    CERT_FILE="/etc/letsencrypt/live/$DOMAIN/fullchain.pem"
    install -d -m 755 "$ACME_ROOT"

    # WebSocket 用 map は単一ファイルとして conf.d に配置し、複数サイト/ドメイン変更時の重複定義を防ぐ
    cat > /etc/nginx/conf.d/jkcnsl-upgrade.conf <<'EOF'
# managed-by: jkcnsl-cache
map $http_upgrade $jkcnsl_connection_upgrade {
    default upgrade;
    ''      close;
}
EOF
    systemctl enable nginx
    IPV6_LISTEN_80=""
    IPV6_LISTEN_443=""
    if [ -f /proc/net/if_inet6 ]; then
        IPV6_LISTEN_80="    listen [::]:80;"
        IPV6_LISTEN_443="    listen [::]:443 ssl;"
    fi

    if [ ! -f "$CERT_FILE" ]; then
        # 本設定は証明書ファイルを参照するため、証明書がないと nginx -t が通らない。
        # 先に HTTP だけの仮設定で Let's Encrypt の確認用パスを公開して証明書を取る
        cat > "$SITE_FILE" <<EOF
# managed-by: jkcnsl-cache（証明書取得用の仮設定。setup.sh が本設定で置き換えます）
server {
    listen 80;
${IPV6_LISTEN_80}
    server_name $DOMAIN;

    location /.well-known/acme-challenge/ {
        root $ACME_ROOT;
    }

    location / {
        return 404;
    }
}
EOF
        ln -sf "$SITE_FILE" "/etc/nginx/sites-enabled/$DOMAIN"
        nginx -t
        systemctl reload-or-restart nginx

        if ! certbot certonly --webroot -w "$ACME_ROOT" -d "$DOMAIN" \
            --non-interactive --agree-tos -m "$EMAIL" \
            --deploy-hook "systemctl reload nginx"; then
            rm -f "/etc/nginx/sites-enabled/$DOMAIN" "$SITE_FILE"
            nginx -t && systemctl reload-or-restart nginx || true
            exit 1
        fi
    else
        echo "証明書は取得済みです: $CERT_FILE"
    fi

    sed -e "s/your-vps\.example\.com/$DOMAIN/g" \
        -e "s|127\.0\.0\.1:5000|127.0.0.1:$PORT|g" \
        -e "s|# __IPV6_LISTEN_80__|$IPV6_LISTEN_80|" \
        -e "s|# __IPV6_LISTEN_443__|$IPV6_LISTEN_443|" \
        "$DEPLOY_DIR/nginx.conf" > "$SITE_FILE"
    ln -sf "$SITE_FILE" "/etc/nginx/sites-enabled/$DOMAIN"
    nginx -t
    systemctl reload-or-restart nginx
fi

echo ""
echo "セットアップ完了 (モード: $MODE)"
echo "PublicBaseUrl: $PUBLIC_URL"
echo "メインポート:   $PORT"
echo "ステータスポート: $STATUS_PORT"
if [[ "$MODE" == "ws" ]]; then
    echo "（ws モードではステータスポートも LAN に公開されます。必要ならファイアウォールで制限してください）"
fi
echo ""
echo "チャンネルの上流URL・API キーなど自分の設定は次のファイルに書いてください"
echo "（appsettings.json より優先され、setup.sh / update.sh で上書きされません）:"
echo "  $APP_DIR/local/appsettings.json"
echo ""
echo "設定後にサービスを再起動:"
echo "  systemctl restart jkcnsl-cache"
