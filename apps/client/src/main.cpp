#include "LoginWindow.h"
#include "MainWindow.h"

#include <QApplication>
#include <QByteArray>
#include <QFile>
#include <QTimer>

namespace {

void logLine(const QString &text)
{
    QFile file(QStringLiteral("selftest.log"));
    if (file.open(QIODevice::WriteOnly | QIODevice::Append)) {
        file.write((text + QStringLiteral("\n")).toUtf8());
    }
}

} // namespace

int main(int argc, char *argv[])
{
    // A blank or whitespace QT_QPA_PLATFORM (easy to produce in cmd with
    // `set VAR= && ...`) makes Qt look for a plugin named " " and abort.
    if (qgetenv("QT_QPA_PLATFORM").trimmed().isEmpty()) {
        qunsetenv("QT_QPA_PLATFORM");
    }

    QApplication app(argc, argv);

    const bool selftest = app.arguments().contains(QStringLiteral("--selftest"));
    LoginWindow login;

    QObject::connect(&login, &LoginWindow::loggedIn,
                     [&login, &app, selftest](const QString &token, const QString &role,
                                              const QString &displayName) {
                         auto *window =
                             new MainWindow(login.serverUrl(), token, role, displayName);
                         window->setAttribute(Qt::WA_DeleteOnClose);
                         window->show();
                         login.hide();
                         if (selftest) {
                             logLine(QStringLiteral("login ok role=%1").arg(role));
                             QTimer::singleShot(1'500, &app, [&app]() { app.exit(0); });
                         }
                     });

    QObject::connect(&login, &LoginWindow::loginFailed, [&app, selftest](const QString &error) {
        if (selftest) {
            logLine(QStringLiteral("login failed: %1").arg(error));
            QTimer::singleShot(0, &app, [&app]() { app.exit(3); });
        }
    });

    if (selftest) {
        logLine(QStringLiteral("selftest start user=%1").arg(qEnvironmentVariable("PRINTWORK_USER")));
        login.setCredentials(qEnvironmentVariable("PRINTWORK_USER").trimmed(),
                             qEnvironmentVariable("PRINTWORK_PASS").trimmed());
        QTimer::singleShot(20'000, &app, [&app]() {
            logLine(QStringLiteral("timeout"));
            app.exit(2);
        });
        QMetaObject::invokeMethod(&login, "submit", Qt::QueuedConnection);
    }

    login.show();
    return app.exec();
}
