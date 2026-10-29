#include "api.h"

#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonValue>

LoginResult parseLoginResponse(const QByteArray &body, int httpStatus)
{
    LoginResult result;
    if (httpStatus != 200) {
        result.error = QStringLiteral("Đăng nhập không thành công");
        return result;
    }
    const QJsonDocument document = QJsonDocument::fromJson(body);
    if (!document.isObject()) {
        result.error = QStringLiteral("Phản hồi không hợp lệ");
        return result;
    }
    const QJsonObject object = document.object();
    result.token = object.value(QStringLiteral("token")).toString();
    result.username = object.value(QStringLiteral("username")).toString();
    result.displayName = object.value(QStringLiteral("display_name")).toString();
    result.role = object.value(QStringLiteral("role")).toString();
    result.ok = !result.token.isEmpty() && !result.role.isEmpty();
    if (!result.ok) {
        result.error = QStringLiteral("Thiếu token hoặc quyền");
    }
    return result;
}

QString shellForRole(const QString &role)
{
    if (role == QLatin1String("manager") || role == QLatin1String("coordinator")) {
        return QStringLiteral("office");
    }
    if (role == QLatin1String("operator")) {
        return QStringLiteral("workshop");
    }
    return QString();
}

QVector<OrderRow> parseOrders(const QByteArray &body)
{
    QVector<OrderRow> rows;
    const QJsonDocument document = QJsonDocument::fromJson(body);
    if (!document.isArray()) {
        return rows;
    }
    for (const QJsonValue &value : document.array()) {
        const QJsonObject object = value.toObject();
        OrderRow row;
        row.id = static_cast<qint64>(object.value(QStringLiteral("id")).toDouble());
        row.code = object.value(QStringLiteral("code")).toString();
        row.customer = object.value(QStringLiteral("customer")).toString();
        row.performer = object.value(QStringLiteral("performer_display_name")).toString();
        row.status = object.value(QStringLiteral("status")).toString();
        rows.append(row);
    }
    return rows;
}

QString statusLabel(const QString &status)
{
    if (status == QLatin1String("done")) {
        return QStringLiteral("Hoàn thành");
    }
    if (status == QLatin1String("cancelled")) {
        return QStringLiteral("Đã hủy");
    }
    return QStringLiteral("Chưa hoàn thành");
}
