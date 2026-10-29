#pragma once

#include <QByteArray>
#include <QString>

struct LoginResult {
    bool ok = false;
    QString token;
    QString username;
    QString displayName;
    QString role;
    QString error;
};

/// Turns a `POST /api/login` response into a result the UI can act on.
LoginResult parseLoginResponse(const QByteArray &body, int httpStatus);

/// "office" for manager and coordinator, "workshop" for operator, empty when
/// the role is unknown.
QString shellForRole(const QString &role);
