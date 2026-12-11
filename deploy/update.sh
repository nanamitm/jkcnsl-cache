#!/bin/bash
# jkcnsl-cache アップデートスクリプト（root で実行）
#
# 使用方法:
#   sudo ./update.sh
#
# appsettings.json と local/（DB・ローカル設定）は上書きしません。
# 新しい版が起動しなかったときは、直前の版に自動で戻します。

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="/opt/jkcnsl-cache"
BACKUP_DIR="$APP_DIR/.previous"
SERVICE="jkcnsl-cache"
SERVICE_USER="jkcnsl"
# 起動後、この秒数のあいだ落ちずに動き続けたら成功とみなす
STARTUP_CHECK_SECONDS=15

if [[ $EUID -ne 0 ]]; then
    echo "エラー: root で実行してください（sudo ./update.sh）" >&2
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

# --- deploy ファイルの場所を自動検出（見つからなければ systemd のユニットは更新しない）---
DEPLOY_DIR=""
for d in "$SCRIPT_DIR" "$SCRIPT_DIR/deploy" "$SCRIPT_DIR/../deploy"; do
    if [ -f "$d/jkcnsl-cache.service" ]; then
        DEPLOY_DIR="$d"
        break
    fi
done

if [ ! -d "$APP_DIR" ]; then
    echo "エラー: $APP_DIR が見つかりません。先に setup.sh を実行してください" >&2
    exit 1
fi

echo "=== jkcnsl-cache アップデート ==="
echo "プロジェクト: $PROJECT_CSPROJ"
echo "配置先: $APP_DIR"
echo ""

export DEBIAN_FRONTEND=noninteractive

# --- 1. Node.js 確認・フロントエンドビルド ---
echo "[1/5] フロントエンドビルド中..."
if ! command -v node &>/dev/null; then
    curl -fsSL https://deb.nodesource.com/setup_lts.x | bash -
    apt-get install -y nodejs
fi
PROJECT_DIR="$(dirname "$PROJECT_CSPROJ")"
CLIENT_DIR="$PROJECT_DIR/client"
if [ -d "$CLIENT_DIR" ]; then
    pushd "$CLIENT_DIR" > /dev/null
    # 別の行にする（set -e は「a && b」の a の失敗では止まらないため）
    npm ci
    npm run build
    popd > /dev/null
    echo "      フロントエンドビルド完了"
fi

# --- 2. ビルド（失敗したらここで止まる。サービスはまだ止めていない）---
echo "[2/5] ビルド中..."
# setup.sh と同じ処理（update.sh だけを別の場所へコピーして使うこともあるので、ここにも持つ）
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
install_dotnet_sdk

PUBLISH_DIR="$(mktemp -d /tmp/jkcnsl-cache-publish.XXXXXX)"
NEED_ROLLBACK=0
# サービスを止めてから差し替えに入るまでの間に失敗したら、今の版のまま起動し直す
NEED_RESTART=0

# Restart=always のため、起動直後に落ちても is-active は active に見えることがある。
# 一定時間待って、同じプロセス（MainPID）のまま動き続けているかで判定する
service_stays_up() {
    local pid="0" now
    for _ in 1 2 3 4 5; do
        pid="$(systemctl show -p MainPID --value "$SERVICE")"
        if [[ "$pid" != "0" ]]; then
            break
        fi
        sleep 1
    done
    if [[ "$pid" == "0" ]]; then
        return 1
    fi
    sleep "$STARTUP_CHECK_SECONDS"
    now="$(systemctl show -p MainPID --value "$SERVICE")"
    systemctl is-active --quiet "$SERVICE" && [[ "$now" == "$pid" ]]
}

rollback() {
    set +e
    echo "直前の版に戻します..." >&2
    systemctl stop "$SERVICE" || true
    if [ -f "$BACKUP_DIR/jkcnsl-cache" ]; then
        install -o root -g root -m 755 "$BACKUP_DIR/jkcnsl-cache" "$APP_DIR/jkcnsl-cache" || true
    fi
    if [ -d "$BACKUP_DIR/wwwroot" ]; then
        rm -rf "$APP_DIR/wwwroot" || true
        cp -rp "$BACKUP_DIR/wwwroot" "$APP_DIR/wwwroot" || true
    fi
    if [ -f "$BACKUP_DIR/jkcnsl-cache.service" ]; then
        install -o root -g root -m 644 "$BACKUP_DIR/jkcnsl-cache.service" /etc/systemd/system/jkcnsl-cache.service || true
    fi
    systemctl daemon-reload || true
    systemctl start "$SERVICE" || true
    if service_stays_up; then
        echo "直前の版で起動しました" >&2
    else
        echo "エラー: 直前の版でも起動できませんでした。journalctl -u $SERVICE で原因を確認してください" >&2
    fi
}

cleanup() {
    local rc=$?
    rm -rf "$PUBLISH_DIR" "$BACKUP_DIR.new"
    if [[ "$rc" -ne 0 && "$NEED_ROLLBACK" -eq 1 ]]; then
        NEED_ROLLBACK=0
        rollback
    elif [[ "$rc" -ne 0 && "$NEED_RESTART" -eq 1 ]]; then
        # 退避の途中で失敗した（まだ差し替えていない）。今の版のまま起動し直す
        echo "エラー: 現在の版の退避に失敗しました。差し替えずに今の版で起動し直します" >&2
        systemctl start "$SERVICE" || true
    fi
}
trap cleanup EXIT
dotnet publish "$PROJECT_CSPROJ" \
    -c Release -r linux-x64 \
    --self-contained true \
    /p:PublishSingleFile=true \
    /p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$PUBLISH_DIR"
echo "      ビルド完了"

# --- 3. サービス停止・今の版を退避 ---
echo "[3/5] サービス停止・現在の版を退避中..."
NEED_RESTART=1
systemctl stop "$SERVICE"
# いったん別の場所へ退避し、全部そろってから入れ替える
# （途中で失敗しても、前回の退避 .previous は消えずに残る）
rm -rf "$BACKUP_DIR.new"
install -d -o root -g root -m 700 "$BACKUP_DIR.new"
if [ -f "$APP_DIR/jkcnsl-cache" ]; then
    cp -p "$APP_DIR/jkcnsl-cache" "$BACKUP_DIR.new/jkcnsl-cache"
fi
if [ -d "$APP_DIR/wwwroot" ]; then
    cp -rp "$APP_DIR/wwwroot" "$BACKUP_DIR.new/wwwroot"
fi
if [ -f /etc/systemd/system/jkcnsl-cache.service ]; then
    cp -p /etc/systemd/system/jkcnsl-cache.service "$BACKUP_DIR.new/jkcnsl-cache.service"
fi
rm -rf "$BACKUP_DIR"
mv "$BACKUP_DIR.new" "$BACKUP_DIR"
NEED_RESTART=0
NEED_ROLLBACK=1

# --- 4. 差し替え ---
echo "[4/5] バイナリ差し替え中..."
# 本体・wwwroot は root 所有（サービスからは書き換えられない）。
# 以前の版は全体を jkcnsl 所有にしていたので、ここで所有者をそろえ直す
chown root:root "$APP_DIR"
chmod 755 "$APP_DIR"
install -o root -g root -m 755 "$PUBLISH_DIR/jkcnsl-cache" "$APP_DIR/jkcnsl-cache"
if [ -d "$PUBLISH_DIR/wwwroot" ]; then
    rm -rf "$APP_DIR/wwwroot"
    cp -r "$PUBLISH_DIR/wwwroot" "$APP_DIR/wwwroot"
    chown -R root:root "$APP_DIR/wwwroot"
    chmod -R u=rwX,go=rX "$APP_DIR/wwwroot"
fi
if [ -f "$APP_DIR/appsettings.json" ]; then
    chown root:"$SERVICE_USER" "$APP_DIR/appsettings.json"
    chmod 640 "$APP_DIR/appsettings.json"
fi
install -d -o "$SERVICE_USER" -g "$SERVICE_USER" -m 750 "$APP_DIR/local" "$APP_DIR/.extract"
chown -R "$SERVICE_USER:$SERVICE_USER" "$APP_DIR/local" "$APP_DIR/.extract"
if [ -n "$DEPLOY_DIR" ]; then
    install -o root -g root -m 644 "$DEPLOY_DIR/jkcnsl-cache.service" /etc/systemd/system/jkcnsl-cache.service
fi
systemctl daemon-reload
echo "      appsettings.json と local/ はそのまま保持します"

# --- 5. サービス起動・確認 ---
echo "[5/5] サービス起動中（${STARTUP_CHECK_SECONDS} 秒ほど様子を見ます）..."
systemctl start "$SERVICE" || true
if service_stays_up; then
    NEED_ROLLBACK=0
    echo "      起動確認 OK"
else
    echo "エラー: 新しい版が起動しないか、起動直後に停止しました" >&2
    journalctl -u "$SERVICE" -n 30 --no-pager || true
    NEED_ROLLBACK=0
    rollback
    exit 1
fi

# --- 旧 nginx 設定の確認（wss モード）---
# 以前の nginx.conf はチャンネル一覧の WebSocket（/api/channels/ws）を通さない。
# 自動では書き換えず、setup.sh の再実行を案内する
if [ -d /etc/nginx/sites-enabled ]; then
    for f in /etc/nginx/sites-enabled/*; do
        [ -e "$f" ] || continue
        if grep -q 'location /watch/' "$f" 2>/dev/null && ! grep -q 'api/channels/ws' "$f" 2>/dev/null; then
            echo ""
            echo "注意: $f は古い nginx 設定です（/api/channels/ws が WebSocket として通りません）。"
            echo "      次のコマンドで設定を作り直してください（appsettings.json・DB・証明書はそのままです）:"
            echo "        sudo bash deploy/setup.sh --mode wss --domain <ドメイン>"
        fi
    done
fi

echo ""
echo "アップデート完了（直前の版は $BACKUP_DIR に残しています）"
