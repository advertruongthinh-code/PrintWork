#pragma once

#include <QByteArray>
#include <QString>
#include <QVector>

struct LoginResult {
    bool ok = false;
    QString token;
    QString username;
    QString displayName;
    QString role;
    QString error;
};

struct OrderRow {
    qint64 id = 0;
    QString code;
    QString customer;
    QString performer;
    QString status;
};

/// Turns a `POST /api/login` response into a result the UI can act on.
LoginResult parseLoginResponse(const QByteArray &body, int httpStatus);

/// Turns a `GET /api/orders` response into rows for the table.
QVector<OrderRow> parseOrders(const QByteArray &body);

/// "office" for manager and coordinator, "workshop" for operator, empty when
/// the role is unknown.
QString shellForRole(const QString &role);

QString statusLabel(const QString &status);
