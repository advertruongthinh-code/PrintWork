#include "LoginWindow.h"
#include "MainWindow.h"

#include <QApplication>
#include <QByteArray>
#include <QTimer>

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
                             QTimer::singleShot(1'500, &app, [&app]() { app.exit(0); });
                         }
                     });

    if (selftest) {
        login.setCredentials(qEnvironmentVariable("PRINTWORK_USER"),
                             qEnvironmentVariable("PRINTWORK_PASS"));
        QTimer::singleShot(20'000, &app, [&app]() { app.exit(2); });
        QMetaObject::invokeMethod(&login, "submit", Qt::QueuedConnection);
    }

    login.show();
    return app.exec();
}
