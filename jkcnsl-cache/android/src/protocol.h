#pragma once
// サーバーとのやり取り（URL・メッセージの組み立てと読み取り）。
// ソケットやタイマーに依存しないので、tests/ で単体テストできる
#include <QJsonObject>
#include <QString>
#include <QVariantList>
#include <QVariantMap>

namespace Protocol {

// http(s)://host[:port] のサーバー URL から、ws(s):// の WebSocket URL を作る（path は "/" 始まり）
QString webSocketUrl(const QString &serverBaseUrl, const QString &path);

// http(s)://host[:port] のサーバー URL から HTTP API の URL を作る（末尾 "/" を取り除き path を結合）
QString httpUrl(const QString &serverBaseUrl, const QString &path);

// ハンドシェイクで送る cookie。サーバーはそのまま Cookie ヘッダーにしてニコニコへ送るので
// "user_session=<値>" の形にそろえる（空なら空）
QString cookieForSession(const QString &userSession);

// seat メッセージの keepIntervalSec（0 や負の値で送り続けないよう 5〜300 秒に収める。既定 30 秒）
int keepSeatIntervalSec(const QJsonObject &seatData);

// postCommentResult のコメント番号（ローカル待避中のサーバーは data.no、上流は data.chat.no。無ければ 0）
int postResultNo(const QJsonObject &resultData);

// コメントサーバーの chat メッセージを QML に渡す形にする
QVariantMap chatToVariant(const QJsonObject &chat);

// 5ch のスレ一覧。ブラウザーで開くので https の URL のスレだけを残す
QVariantList nichanThreadsToVariant(const QJsonObject &message);

// postComment メッセージ
QJsonObject buildPostComment(const QString &text, bool anonymous, const QString &color,
                             const QString &size, const QString &position, qint64 vpos);

// 再接続の待ち時間を倍にする（最大 30 秒）
int nextReconnectDelayMs(int currentMs);

} // namespace Protocol
