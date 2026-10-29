#pragma once

#include <QJsonObject>
#include <QObject>
#include <QString>
#include <QVector>

#include <functional>

#include "api.h"

class QNetworkAccessManager;
class QNetworkReply;

class ApiClient : public QObject
{
    Q_OBJECT

public:
    using ListCallback = std::function<void(bool, QVector<OrderRow>, QString)>;
    using DoneCallback = std::function<void(bool, QString)>;

    ApiClient(QString baseUrl, QString token, QObject *parent = nullptr);

    void listOrders(ListCallback callback);
    void createDraft(const QJsonObject &body, DoneCallback callback);
    void command(const QJsonObject &envelope, DoneCallback callback);

private:
    QNetworkReply *get(const QString &path);
    QNetworkReply *post(const QString &path, const QJsonObject &body);

    QString base_;
    QString token_;
    QNetworkAccessManager *network_ = nullptr;
};
