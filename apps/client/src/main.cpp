#include "LoginWindow.h"
#include "MainWindow.h"

#include <QApplication>
#include <QTimer>

int main(int argc, char *argv[])
{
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
