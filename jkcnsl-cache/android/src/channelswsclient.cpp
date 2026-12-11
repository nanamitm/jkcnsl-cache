#include "channelswsclient.h"
#include "protocol.h"
#include <QJsonDocument>

ChannelsWsClient::ChannelsWsClient(QObject *parent)
    : QObject(parent)
{
    connect(&m_ws, &QWebSocket::connected,
            this, &ChannelsWsClient::onConnected);
    connect(&m_ws, &QWebSocket::disconnected,
            this, &ChannelsWsClient::onDisconnected);
    connect(&m_ws, &QWebSocket::textMessageReceived,
            this, &ChannelsWsClient::onTextMessage);
    connect(&m_ws, &QWebSocket::errorOccurred,
            this, &ChannelsWsClient::onError);

    m_reconnectTimer.setSingleShot(true);
    connect(&m_reconnectTimer, &QTimer::timeout, this, [this]() {
        if (m_shouldConnect)
            m_ws.open(QUrl(buildWsUrl()));
    });
}

QString ChannelsWsClient::buildWsUrl() const {
    return Protocol::webSocketUrl(m_baseUrl, QStringLiteral("/api/channels/ws"));
}

ChannelsWsClient::~ChannelsWsClient() {
    m_shouldConnect = false;
    m_reconnectTimer.stop();
    m_ws.disconnect(this);
    m_ws.abort();
}

void ChannelsWsClient::connectTo(const QString &serverBaseUrl) {
    m_lastErrorText.clear();
    // abort() は disconnected を同期で出す。再接続を止めてから切らないと、onDisconnected が
    // 1 秒後の再接続を仕掛け、この後で開いた接続をそのタイマーが開き直してしまう
    m_shouldConnect = false;
    m_ws.abort();
    m_reconnectTimer.stop();
    m_baseUrl = serverBaseUrl;
    m_shouldConnect = true;
    m_reconnectMs = 1000;
    m_ws.open(QUrl(buildWsUrl()));
}

void ChannelsWsClient::disconnectNow() {
    m_shouldConnect = false;
    m_reconnectTimer.stop();
    m_ws.close();
}

void ChannelsWsClient::onConnected() {
    m_lastErrorText.clear();
    m_connected = true;
    m_reconnectMs = 1000;
    emit connectedChanged();
}

void ChannelsWsClient::onDisconnected() {
    const bool was = m_connected;
    m_connected = false;
    if (was) emit connectedChanged();
    if (m_shouldConnect) scheduleReconnect();
}

void ChannelsWsClient::onTextMessage(const QString &message) {
    const auto doc = QJsonDocument::fromJson(message.toUtf8());
    if (!doc.isObject()) return;
    const auto obj = doc.object();
    const QString type = obj[QStringLiteral("type")].toString();
    if (type == QLatin1String("snapshot"))
        emit snapshotReceived(obj);
    else if (type == QLatin1String("stats"))
        emit statsReceived(obj);
    else if (type == QLatin1String("programs"))
        emit programsReceived(obj);
}

void ChannelsWsClient::onError(QAbstractSocket::SocketError) {
    // 再試行のたびに同じエラーを出さないよう、前回と内容が変わったときだけ知らせる
    // （次につながったら忘れるので、切れ直したときはまた知らせる）
    const QString text = m_ws.errorString();
    if (text != m_lastErrorText) {
        m_lastErrorText = text;
        emit errorMessage(text);
    }
    if (m_shouldConnect)
        scheduleReconnect();
}

void ChannelsWsClient::scheduleReconnect() {
    // errorOccurred と disconnected の両方から呼ばれるので、待っている間は二重に延ばさない
    if (m_reconnectTimer.isActive()) return;
    m_reconnectTimer.start(m_reconnectMs);
    m_reconnectMs = Protocol::nextReconnectDelayMs(m_reconnectMs);
}
