#include "commentwsclient.h"
#include "protocol.h"
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QNetworkRequest>

CommentWsClient::CommentWsClient(QObject *parent)
    : QObject(parent)
{
    connect(&m_ws, &QWebSocket::connected,
            this, &CommentWsClient::onConnected);
    connect(&m_ws, &QWebSocket::disconnected,
            this, &CommentWsClient::onDisconnected);
    connect(&m_ws, &QWebSocket::textMessageReceived,
            this, &CommentWsClient::onTextMessage);
    connect(&m_ws, &QWebSocket::errorOccurred,
            this, [this](QAbstractSocket::SocketError) {
                if (m_shouldConnect && !m_reconnectTimer.isActive())
                    scheduleReconnect();
            });

    m_reconnectTimer.setSingleShot(true);
    connect(&m_reconnectTimer, &QTimer::timeout, this, [this]() {
        if (m_shouldConnect) doConnect();
    });
}

void CommentWsClient::doConnect() {
    QNetworkRequest req{QUrl(Protocol::webSocketUrl(m_baseUrl, QStringLiteral("/comment/") + m_channel))};
    req.setRawHeader("Sec-WebSocket-Protocol", "msg.nicovideo.jp#json");
    m_ws.open(req);
}

CommentWsClient::~CommentWsClient() {
    m_shouldConnect = false;
    m_reconnectTimer.stop();
    m_ws.disconnect(this);
    m_ws.abort();
}

void CommentWsClient::connectTo(const QString &serverBaseUrl, const QString &channel) {
    // abort() は disconnected を同期で出すので、先に再接続を止めておく
    m_shouldConnect = false;
    m_ws.abort();
    m_reconnectTimer.stop();
    m_baseUrl  = serverBaseUrl;
    m_channel  = channel;
    m_shouldConnect = true;
    m_reconnectMs   = 1000;
    clearNichanThreads();
    emit channelChanged();
    doConnect();
}

void CommentWsClient::disconnectNow() {
    m_shouldConnect = false;
    m_reconnectTimer.stop();
    m_ws.close();
    clearNichanThreads();
    if (!m_channel.isEmpty()) {
        m_channel.clear();
        emit channelChanged();
    }
}

void CommentWsClient::onConnected() {
    m_connected = true;
    m_reconnectMs = 1000;
    emit connectedChanged();
}

void CommentWsClient::onDisconnected() {
    const bool was = m_connected;
    m_connected = false;
    if (was) emit connectedChanged();
    if (m_shouldConnect) scheduleReconnect();
}

void CommentWsClient::onTextMessage(const QString &message) {
    const auto doc = QJsonDocument::fromJson(message.toUtf8());
    if (!doc.isObject()) return;
    const auto obj = doc.object();
    if (obj.contains(QStringLiteral("nichan_threads"))) {
        handleNichanThreads(obj[QStringLiteral("nichan_threads")].toObject());
        return;
    }
    if (!obj.contains(QStringLiteral("chat"))) return;

    emit chatReceived(Protocol::chatToVariant(obj[QStringLiteral("chat")].toObject()));
}

// サーバーは接続時・スレの選び直し時に、その時点のスレ一覧をまるごと送ってくる。
// 並びはサーバー側で番組に一致するスレ優先・新しいスレ優先に揃えてある
void CommentWsClient::handleNichanThreads(const QJsonObject &message) {
    // ブラウザーで開くので https の URL のスレに限る（サーバーは 5ch の https URL を送る）
    m_nichanThreads = Protocol::nichanThreadsToVariant(message);
    emit nichanThreadsChanged();
}

void CommentWsClient::clearNichanThreads() {
    if (m_nichanThreads.isEmpty()) return;
    m_nichanThreads.clear();
    emit nichanThreadsChanged();
}

void CommentWsClient::scheduleReconnect() {
    // errorOccurred と disconnected の両方から呼ばれるので、待っている間は二重に延ばさない
    if (m_reconnectTimer.isActive()) return;
    m_reconnectTimer.start(m_reconnectMs);
    m_reconnectMs = Protocol::nextReconnectDelayMs(m_reconnectMs);
}
