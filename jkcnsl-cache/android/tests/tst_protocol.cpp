#include <QJsonArray>
#include <QJsonDocument>
#include <QtTest>
#include "protocol.h"

class TestProtocol : public QObject {
    Q_OBJECT

private slots:
    void webSocketUrl_data() {
        QTest::addColumn<QString>("base");
        QTest::addColumn<QString>("expected");
        QTest::newRow("https") << "https://example.test" << "wss://example.test/watch/jk1";
        QTest::newRow("http+port") << "http://192.168.1.2:5000" << "ws://192.168.1.2:5000/watch/jk1";
        QTest::newRow("trailing slash") << "https://example.test/" << "wss://example.test/watch/jk1";
        QTest::newRow("upper case scheme") << "HTTPS://example.test" << "wss://example.test/watch/jk1";
        QTest::newRow("already ws") << "ws://example.test" << "ws://example.test/watch/jk1";
        QTest::newRow("spaces") << "  https://example.test  " << "wss://example.test/watch/jk1";
        // ホスト名などに "http://" が含まれていても先頭だけを置き換える
        QTest::newRow("scheme only at start") << "https://example.test/http://x" << "wss://example.test/http://x/watch/jk1";
    }
    void webSocketUrl() {
        QFETCH(QString, base);
        QFETCH(QString, expected);
        QCOMPARE(Protocol::webSocketUrl(base, QStringLiteral("/watch/jk1")), expected);
    }

    void httpUrl() {
        QCOMPARE(Protocol::httpUrl(QStringLiteral("https://example.test"), QStringLiteral("/api/login")),
                 QStringLiteral("https://example.test/api/login"));
        QCOMPARE(Protocol::httpUrl(QStringLiteral("https://example.test/"), QStringLiteral("/api/login")),
                 QStringLiteral("https://example.test/api/login"));
        QCOMPARE(Protocol::httpUrl(QStringLiteral("  http://localhost:5000///  "), QStringLiteral("/api/programs/schedule")),
                 QStringLiteral("http://localhost:5000/api/programs/schedule"));
    }

    void cookieForSession() {
        QCOMPARE(Protocol::cookieForSession(QString()), QString());
        QCOMPARE(Protocol::cookieForSession(QStringLiteral("abc")), QStringLiteral("user_session=abc"));
        QCOMPARE(Protocol::cookieForSession(QStringLiteral("user_session=abc")), QStringLiteral("user_session=abc"));
    }

    void keepSeatIntervalSec() {
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{}), 30);
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{{"keepIntervalSec", 0}}), 5);
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{{"keepIntervalSec", -10}}), 5);
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{{"keepIntervalSec", 60}}), 60);
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{{"keepIntervalSec", 100000}}), 300);
        QCOMPARE(Protocol::keepSeatIntervalSec(QJsonObject{{"keepIntervalSec", "x"}}), 30);
    }

    void postResultNo() {
        // ローカル待避中のサーバー
        QCOMPARE(Protocol::postResultNo(QJsonObject{{"status", "ok"}, {"no", 1234}}), 1234);
        // 上流（ニコ生）
        QCOMPARE(Protocol::postResultNo(QJsonObject{{"chat", QJsonObject{{"no", 55}}}}), 55);
        // data.no が優先
        QCOMPARE(Protocol::postResultNo(QJsonObject{{"no", 1}, {"chat", QJsonObject{{"no", 2}}}}), 1);
        QCOMPARE(Protocol::postResultNo(QJsonObject{}), 0);
    }

    void chatToVariant() {
        const auto chat = QJsonDocument::fromJson(R"({
            "thread":"t1","no":10,"vpos":250,"date":1767225600,"user_id":"u1",
            "premium":1,"anonymity":1,"content":"こんにちは","mail":"184 red"
        })").object();
        const QVariantMap m = Protocol::chatToVariant(chat);
        QCOMPARE(m.value("thread").toString(), QStringLiteral("t1"));
        QCOMPARE(m.value("no").toInt(), 10);
        QCOMPARE(m.value("vpos").toInt(), 250);
        QCOMPARE(m.value("date").toLongLong(), 1767225600LL);
        QCOMPARE(m.value("userId").toString(), QStringLiteral("u1"));
        QCOMPARE(m.value("premium").toInt(), 1);
        QCOMPARE(m.value("anonymity").toInt(), 1);
        QCOMPARE(m.value("content").toString(), QStringLiteral("こんにちは"));
        QCOMPARE(m.value("mail").toString(), QStringLiteral("184 red"));
    }

    void nichanThreadsKeepOnlyHttps() {
        const auto thread = [](const char *id, const char *title, const char *url,
                               bool programMatch = false, bool finished = false) {
            return QJsonObject{{"id", id}, {"title", QString::fromUtf8(title)}, {"url", url},
                               {"programMatch", programMatch}, {"finished", finished}};
        };
        const QJsonObject message{{"threads", QJsonArray{
            thread("1", "実況スレ1", "https://example.test/test/read.cgi/a/1/", true, false),
            thread("2", "危険", "javascript:alert(1)"),
            thread("3", "http", "http://example.test/3"),
            thread("4", "終了", "https://example.test/4", false, true),
        }}};
        const QVariantList threads = Protocol::nichanThreadsToVariant(message);
        QCOMPARE(threads.size(), 2);
        const auto first = threads.at(0).toMap();
        QCOMPARE(first.value("id").toString(), QStringLiteral("1"));
        QCOMPARE(first.value("title").toString(), QStringLiteral("実況スレ1"));
        QVERIFY(first.value("programMatch").toBool());
        QVERIFY(!first.value("finished").toBool());
        QCOMPARE(threads.at(1).toMap().value("id").toString(), QStringLiteral("4"));
        QVERIFY(threads.at(1).toMap().value("finished").toBool());
        QVERIFY(Protocol::nichanThreadsToVariant(QJsonObject{}).isEmpty());
    }

    void buildPostComment() {
        const auto msg = Protocol::buildPostComment(QStringLiteral("test"), true, QStringLiteral("red"),
                                                    QStringLiteral("big"), QStringLiteral("ue"), 1234);
        QCOMPARE(msg.value("type").toString(), QStringLiteral("postComment"));
        const auto data = msg.value("data").toObject();
        QCOMPARE(data.value("text").toString(), QStringLiteral("test"));
        QCOMPARE(data.value("vpos").toInteger(), 1234);
        QCOMPARE(data.value("isAnonymous").toBool(), true);
        QCOMPARE(data.value("color").toString(), QStringLiteral("red"));
        QCOMPARE(data.value("size").toString(), QStringLiteral("big"));
        QCOMPARE(data.value("position").toString(), QStringLiteral("ue"));
        QCOMPARE(data.value("mail").toString(), QStringLiteral("184 red big ue"));
    }

    void buildPostCommentOmitsEmpty() {
        const auto data = Protocol::buildPostComment(QStringLiteral("x"), false, {}, {}, {}, 0)
                              .value("data").toObject();
        QCOMPARE(data.value("isAnonymous").toBool(), false);
        QVERIFY(!data.contains("color"));
        QVERIFY(!data.contains("size"));
        QVERIFY(!data.contains("position"));
        QVERIFY(!data.contains("mail"));
    }

    void nextReconnectDelayMs() {
        QCOMPARE(Protocol::nextReconnectDelayMs(1000), 2000);
        QCOMPARE(Protocol::nextReconnectDelayMs(16000), 30000);
        QCOMPARE(Protocol::nextReconnectDelayMs(30000), 30000);
    }
};

QTEST_GUILESS_MAIN(TestProtocol)
#include "tst_protocol.moc"
