#include "protocol.h"
#include <QJsonArray>
#include <QtGlobal>

namespace Protocol {

QString webSocketUrl(const QString &serverBaseUrl, const QString &path) {
    QString url = serverBaseUrl.trimmed();
    if (url.startsWith(QLatin1String("https://"), Qt::CaseInsensitive))
        url = QStringLiteral("wss://") + url.mid(8);
    else if (url.startsWith(QLatin1String("http://"), Qt::CaseInsensitive))
        url = QStringLiteral("ws://") + url.mid(7);
    // 設定で末尾に / を付けていても "//watch/..." にならないようにする
    while (url.endsWith(QLatin1Char('/')))
        url.chop(1);
    return url + path;
}

QString httpUrl(const QString &serverBaseUrl, const QString &path) {
    QString url = serverBaseUrl.trimmed();
    while (url.endsWith(QLatin1Char('/')))
        url.chop(1);
    return url + path;
}

QString cookieForSession(const QString &userSession) {
    if (userSession.isEmpty())
        return {};
    return userSession.startsWith(QLatin1String("user_session="))
        ? userSession
        : QStringLiteral("user_session=") + userSession;
}

int keepSeatIntervalSec(const QJsonObject &seatData) {
    return qBound(5, seatData[QStringLiteral("keepIntervalSec")].toInt(30), 300);
}

int postResultNo(const QJsonObject &resultData) {
    if (resultData.contains(QStringLiteral("no")))
        return resultData[QStringLiteral("no")].toInt();
    return resultData[QStringLiteral("chat")].toObject()[QStringLiteral("no")].toInt();
}

QVariantMap chatToVariant(const QJsonObject &chat) {
    QVariantMap map;
    map[QStringLiteral("thread")]    = chat[QStringLiteral("thread")].toString();
    map[QStringLiteral("no")]        = chat[QStringLiteral("no")].toInt();
    map[QStringLiteral("vpos")]      = chat[QStringLiteral("vpos")].toInt();
    map[QStringLiteral("date")]      = static_cast<qint64>(chat[QStringLiteral("date")].toDouble());
    map[QStringLiteral("userId")]    = chat[QStringLiteral("user_id")].toString();
    map[QStringLiteral("premium")]   = chat[QStringLiteral("premium")].toInt();
    map[QStringLiteral("anonymity")] = chat[QStringLiteral("anonymity")].toInt();
    map[QStringLiteral("content")]   = chat[QStringLiteral("content")].toString();
    map[QStringLiteral("mail")]      = chat[QStringLiteral("mail")].toString();
    return map;
}

QVariantList nichanThreadsToVariant(const QJsonObject &message) {
    QVariantList threads;
    for (const auto &value : message[QStringLiteral("threads")].toArray()) {
        const auto t = value.toObject();
        const QString url = t[QStringLiteral("url")].toString();
        if (!url.startsWith(QLatin1String("https://"))) continue;
        QVariantMap map;
        map[QStringLiteral("id")]           = t[QStringLiteral("id")].toString();
        map[QStringLiteral("title")]        = t[QStringLiteral("title")].toString();
        map[QStringLiteral("url")]          = url;
        map[QStringLiteral("programMatch")] = t[QStringLiteral("programMatch")].toBool();
        map[QStringLiteral("finished")]     = t[QStringLiteral("finished")].toBool();
        threads.append(map);
    }
    return threads;
}

QJsonObject buildPostComment(const QString &text, bool anonymous, const QString &color,
                             const QString &size, const QString &position, qint64 vpos) {
    QStringList mailParts;
    if (anonymous)           mailParts << QStringLiteral("184");
    if (!color.isEmpty())    mailParts << color;
    if (!size.isEmpty())     mailParts << size;
    if (!position.isEmpty()) mailParts << position;

    QJsonObject postData;
    postData[QStringLiteral("text")]        = text;
    postData[QStringLiteral("vpos")]        = vpos;
    postData[QStringLiteral("isAnonymous")] = anonymous;
    if (!color.isEmpty())    postData[QStringLiteral("color")]    = color;
    if (!size.isEmpty())     postData[QStringLiteral("size")]     = size;
    if (!position.isEmpty()) postData[QStringLiteral("position")] = position;
    if (!mailParts.isEmpty())
        postData[QStringLiteral("mail")] = mailParts.join(QLatin1Char(' '));

    QJsonObject msg;
    msg[QStringLiteral("type")] = QStringLiteral("postComment");
    msg[QStringLiteral("data")] = postData;
    return msg;
}

int nextReconnectDelayMs(int currentMs) {
    return qMin(currentMs * 2, 30'000);
}

} // namespace Protocol
