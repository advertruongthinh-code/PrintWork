#include "api.h"

#include <QJsonDocument>
#include <QJsonObject>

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
