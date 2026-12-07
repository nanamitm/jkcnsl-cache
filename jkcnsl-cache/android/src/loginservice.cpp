#include "loginservice.h"
#include "protocol.h"
#include <QJsonDocument>
#include <QJsonObject>
#include <QNetworkReply>
#include <QNetworkRequest>

LoginService::LoginService(QObject *parent)
    : QObject(parent)
{}

void LoginService::login(const QString &baseUrl,
                         const QString &email,
                         const QString &password,
                         const QString &mfaTrustedDeviceToken)
{
    if (m_loading) return;
    setLoading(true);
    setError({});

    QJsonObject body;
    body[QStringLiteral("email")]    = email;
    body[QStringLiteral("password")] = password;
    if (!mfaTrustedDeviceToken.isEmpty())
        body[QStringLiteral("mfaTrustedDeviceToken")] = mfaTrustedDeviceToken;

    QNetworkRequest req(QUrl(Protocol::httpUrl(baseUrl, QStringLiteral("/api/login"))));
    req.setHeader(QNetworkRequest::ContentTypeHeader, QStringLiteral("application/json"));
    req.setTransferTimeout(15000);
    auto *reply = m_nam.post(req, QJsonDocument(body).toJson(QJsonDocument::Compact));
    connect(reply, &QNetworkReply::finished, this, [this, reply]() {
        reply->deleteLater();
        setLoading(false);
        handleLoginReply(reply);
    });
}

void LoginService::submitMfa(const QString &baseUrl,
                              const QString &mfaToken,
                              const QString &otp,
                              bool trustDevice)
{
    if (m_loading) return;
    setLoading(true);
    setError({});

    QJsonObject body;
    body[QStringLiteral("mfaToken")]    = mfaToken;
    body[QStringLiteral("otp")]         = otp;
    body[QStringLiteral("trustDevice")] = trustDevice;

    QNetworkRequest req(QUrl(Protocol::httpUrl(baseUrl, QStringLiteral("/api/login/mfa"))));
    req.setHeader(QNetworkRequest::ContentTypeHeader, QStringLiteral("application/json"));
    req.setTransferTimeout(15000);
    auto *reply = m_nam.post(req, QJsonDocument(body).toJson(QJsonDocument::Compact));
    connect(reply, &QNetworkReply::finished, this, [this, reply]() {
        reply->deleteLater();
        setLoading(false);
        handleLoginReply(reply);
    });
}

void LoginService::handleLoginReply(QNetworkReply *reply) {
    const auto obj = QJsonDocument::fromJson(reply->readAll()).object();
    if (reply->error() != QNetworkReply::NoError) {
        // 回数制限（429）などはサーバーが本文の error に日本語の説明を入れて返すので、それを優先する
        const QString serverError = obj[QStringLiteral("error")].toString();
        setError(serverError.isEmpty() ? reply->errorString() : serverError);
        return;
    }

    if (obj.contains(QStringLiteral("error"))) {
        setError(obj[QStringLiteral("error")].toString());
        return;
    }
    if (obj[QStringLiteral("mfaRequired")].toBool()) {
        emit mfaRequired(obj[QStringLiteral("mfaToken")].toString());
        return;
    }
    emit loginSuccess(
        obj[QStringLiteral("userSession")].toString(),
        obj[QStringLiteral("mfaTrustedDeviceToken")].toString()
    );
}

void LoginService::setLoading(bool v) {
    if (m_loading == v) return;
    m_loading = v;
    emit loadingChanged();
}

void LoginService::setError(const QString &e) {
    if (m_error == e) return;
    m_error = e;
    emit errorChanged();
}
