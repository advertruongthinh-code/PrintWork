#include "ApiClient.h"

#include <QJsonDocument>
#include <QJsonObject>
#include <QNetworkAccessManager>
#include <QNetworkReply>
#include <QNetworkRequest>
#include <QUrl>

namespace {

QString errorText(const QByteArray &body, int status)
{
    const QJsonDocument document = QJsonDocument::fromJson(body);
    if (document.isObject()) {
        const QString code = document.object().value(QStringLiteral("error")).toString();
        if (!code.isEmpty()) {
            return code;
        }
    }
    return QStringLiteral("HTTP %1").arg(status);
}

} // namespace

ApiClient::ApiClient(QString baseUrl, QString token, QObject *parent)
    : QObject(parent)
    , base_(std::move(baseUrl))
    , token_(std::move(token))
    , network_(new QNetworkAccessManager(this))
{
}

QNetworkReply *ApiClient::get(const QString &path)
{
    QNetworkRequest request(QUrl(base_ + path));
    request.setRawHeader("Authorization", ("Bearer " + token_).toUtf8());
    return network_->get(request);
}

QNetworkReply *ApiClient::post(const QString &path, const QJsonObject &body)
{
    QNetworkRequest request(QUrl(base_ + path));
    request.setHeader(QNetworkRequest::ContentTypeHeader, QStringLiteral("application/json"));
    request.setRawHeader("Authorization", ("Bearer " + token_).toUtf8());
    return network_->post(request, QJsonDocument(body).toJson());
}

void ApiClient::listOrders(ListCallback callback)
{
    QNetworkReply *reply = get(QStringLiteral("/api/orders?limit=100"));
    connect(reply, &QNetworkReply::finished, this, [reply, callback]() {
        const QByteArray body = reply->readAll();
        const int status = reply->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
        reply->deleteLater();
        if (status != 200) {
            callback(false, {}, errorText(body, status));
            return;
        }
        callback(true, parseOrders(body), QString());
    });
}

void ApiClient::createDraft(const QJsonObject &body, DoneCallback callback)
{
    QNetworkReply *reply = post(QStringLiteral("/api/orders"), body);
    connect(reply, &QNetworkReply::finished, this, [reply, callback]() {
        const QByteArray body = reply->readAll();
        const int status = reply->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
        reply->deleteLater();
        callback(status == 201, status == 201 ? QString() : errorText(body, status));
    });
}

void ApiClient::command(const QJsonObject &envelope, DoneCallback callback)
{
    QNetworkReply *reply = post(QStringLiteral("/api/commands"), envelope);
    connect(reply, &QNetworkReply::finished, this, [reply, callback]() {
        const QByteArray body = reply->readAll();
        const int status = reply->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
        reply->deleteLater();
        callback(status == 200, status == 200 ? QString() : errorText(body, status));
    });
}
