#include "api.h"

#include <QtTest>

class TestApi : public QObject
{
    Q_OBJECT

private slots:
    void a_successful_login_carries_token_and_role()
    {
        const QByteArray body = R"({"token":"abc","username":"Thao","display_name":"Thảo","role":"coordinator"})";
        const LoginResult result = parseLoginResponse(body, 200);
        QVERIFY(result.ok);
        QCOMPARE(result.token, QStringLiteral("abc"));
        QCOMPARE(result.role, QStringLiteral("coordinator"));
        QCOMPARE(shellForRole(result.role), QStringLiteral("office"));
    }

    void a_rejected_login_reports_an_error()
    {
        const LoginResult result = parseLoginResponse(R"({"error":"invalid_credentials"})", 401);
        QVERIFY(!result.ok);
        QVERIFY(!result.error.isEmpty());
    }

    void roles_route_to_the_right_shell()
    {
        QCOMPARE(shellForRole(QStringLiteral("manager")), QStringLiteral("office"));
        QCOMPARE(shellForRole(QStringLiteral("coordinator")), QStringLiteral("office"));
        QCOMPARE(shellForRole(QStringLiteral("operator")), QStringLiteral("workshop"));
        QVERIFY(shellForRole(QStringLiteral("guest")).isEmpty());
    }

    /// Guards the MSVC /utf-8 flag: without it the literal is decoded with the
    /// system code page and the UI shows mojibake.
    void vietnamese_literals_are_utf8()
    {
        const QString literal = QStringLiteral("Đăng nhập");
        const QString expected = QString::fromUtf8("\xC4\x90\xC4\x83ng nh\xE1\xBA\xADp");
        QCOMPARE(literal, expected);
    }

    void orders_are_parsed_for_the_table()
    {
        const QByteArray body = R"([{"id":7,"code":"PW-2026-000007","customer":"Khach A",
            "performer_display_name":"In 01","status":"not_started"}])";
        const QVector<OrderRow> rows = parseOrders(body);
        QCOMPARE(rows.size(), 1);
        QCOMPARE(rows.at(0).id, qint64(7));
        QCOMPARE(rows.at(0).code, QStringLiteral("PW-2026-000007"));
        QCOMPARE(statusLabel(rows.at(0).status), QStringLiteral("Chưa hoàn thành"));
        QCOMPARE(statusLabel(QStringLiteral("done")), QStringLiteral("Hoàn thành"));
    }
};

QTEST_MAIN(TestApi)
#include "test_api.moc"
