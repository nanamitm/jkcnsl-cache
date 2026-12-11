#!/bin/bash
# jkcnsl-cache アンインストールスクリプト（root で実行）
# setup.sh でセットアップした環境を削除します
#
# 使用方法:
#   sudo ./uninstall.sh            DB とローカル設定（local/・appsettings.json）は
#                                  /var/backups/ に退避してから削除します
#   sudo ./uninstall.sh --purge    退避せずに DB とローカル設定も削除します

set -euo pipefail
APP_DIR="/opt/jkcnsl-cache"
ACME_ROOT="/var/www/jkcnsl-acme"
NGINX_MARKER="managed-by: jkcnsl-cache"
PURGE=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --purge) PURGE=1; shift ;;
        -h|--help) sed -n '5,8p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "不明なオプション: $1" >&2; exit 1 ;;
    esac
done

if [[ $EUID -ne 0 ]]; then
    echo "エラー: root で実行してください（sudo ./uninstall.sh）" >&2
    exit 1
fi

echo "jkcnsl-cache をアンインストールします..."

# --- 1. systemd サービス停止・削除 ---
if systemctl is-active --quiet jkcnsl-cache 2>/dev/null; then
    echo "サービスを停止します..."
    systemctl stop jkcnsl-cache
fi
if systemctl is-enabled --quiet jkcnsl-cache 2>/dev/null; then
    systemctl disable jkcnsl-cache
fi
if [ -f /etc/systemd/system/jkcnsl-cache.service ]; then
    rm /etc/systemd/system/jkcnsl-cache.service
    systemctl daemon-reload
    echo "systemd サービスを削除しました"
fi

# --- 2. nginx 設定削除 ---
# setup.sh が置いた設定には目印の行（managed-by: jkcnsl-cache）がある。目印のある設定だけを消す
NGINX_REMOVED=0
if [ -d /etc/nginx/sites-available ]; then
    for f in /etc/nginx/sites-available/*; do
        [ -f "$f" ] || continue
        if grep -qF "$NGINX_MARKER" "$f"; then
            for link in /etc/nginx/sites-enabled/*; do
                if [ -L "$link" ] && [ "$(readlink -f "$link")" = "$(readlink -f "$f")" ]; then
                    rm "$link"
                fi
            done
            rm "$f"
            echo "nginx 設定を削除しました: $f"
            NGINX_REMOVED=1
        elif grep -q 'location /watch/' "$f" && grep -q 'location /comment/' "$f"; then
            # 目印のない以前の版の設定。ほかのサイトの可能性もあるので自動では消さない
            echo "注意: 以前の版の jkcnsl-cache 用と思われる nginx 設定が残っています（自動では削除しません）: $f"
            echo "      不要なら sites-enabled のリンクと一緒に削除して nginx を再読み込みしてください"
        fi
    done
fi
if [ "$NGINX_REMOVED" -eq 1 ]; then
    rm -f /etc/nginx/conf.d/jkcnsl-upgrade.conf
    if command -v nginx &>/dev/null && systemctl is-active --quiet nginx 2>/dev/null; then
        if nginx -t; then
            systemctl reload nginx || echo "警告: nginx のリロードに失敗しました" >&2
        else
            echo "警告: nginx -t が失敗したためリロードをスキップしました" >&2
        fi
    fi
fi
rm -rf "$ACME_ROOT"

# --- 3. アプリディレクトリ削除（DB・ローカル設定は既定で退避）---
if [ -d "$APP_DIR" ]; then
    if [ "$PURGE" -eq 0 ] && { [ -d "$APP_DIR/local" ] || [ -f "$APP_DIR/appsettings.json" ]; }; then
        BACKUP_DIR="/var/backups/jkcnsl-cache-$(date +%Y%m%d-%H%M%S)"
        install -d -m 700 "$BACKUP_DIR"
        if [ -d "$APP_DIR/local" ]; then
            cp -a "$APP_DIR/local" "$BACKUP_DIR/local"
        fi
        if [ -f "$APP_DIR/appsettings.json" ]; then
            cp -a "$APP_DIR/appsettings.json" "$BACKUP_DIR/appsettings.json"
        fi
        echo "DB とローカル設定を退避しました: $BACKUP_DIR"
    fi
    rm -rf "$APP_DIR"
    echo "アプリディレクトリを削除しました: $APP_DIR"
fi

# --- 4. 実行ユーザー削除 ---
if id jkcnsl &>/dev/null; then
    userdel jkcnsl
    echo "ユーザー jkcnsl を削除しました"
fi

echo ""
echo "アンインストール完了。"
echo ""
echo "以下は自動削除されません（他のサービスで利用中の可能性があるため）："
echo "  - dotnet-sdk-10.0 パッケージ（/opt/dotnet に入れた場合はそのディレクトリ）"
echo "  - nginx パッケージ"
echo "  - certbot / TLS 証明書"
echo ""
echo "手動で削除する場合："
echo "  certbot delete --cert-name <ドメイン>"
echo "  apt remove --purge nginx certbot dotnet-sdk-10.0"
