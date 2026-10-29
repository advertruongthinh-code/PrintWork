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
};

QTEST_MAIN(TestApi)
#include "test_api.moc"
