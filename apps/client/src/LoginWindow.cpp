#include "LoginWindow.h"

#include "api.h"

#include <QFormLayout>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QNetworkAccessManager>
#include <QNetworkReply>
#include <QNetworkRequest>
#include <QPushButton>
#include <QUrl>
#include <QVBoxLayout>

LoginWindow::LoginWindow(QWidget *parent)
    : QWidget(parent)
    , network_(new QNetworkAccessManager(this))
{
    setWindowTitle(QStringLiteral("PrintWork - Đăng nhập"));

    server_ = new QLineEdit(QStringLiteral("https://printwork.nas-adver-tt-hq.synology.me"), this);
    user_ = new QLineEdit(this);
    password_ = new QLineEdit(this);
    password_->setEchoMode(QLineEdit::Password);
    status_ = new QLabel(this);
    status_->setWordWrap(true);
    button_ = new QPushButton(QStringLiteral("Đăng nhập"), this);

    auto *form = new QFormLayout;
    form->addRow(QStringLiteral("Máy chủ"), server_);
    form->addRow(QStringLiteral("Tài khoản"), user_);
    form->addRow(QStringLiteral("Mật khẩu"), password_);

    auto *layout = new QVBoxLayout(this);
    layout->addLayout(form);
    layout->addWidget(button_);
    layout->addWidget(status_);

    connect(button_, &QPushButton::clicked, this, &LoginWindow::submit);
    connect(password_, &QLineEdit::returnPressed, this, &LoginWindow::submit);
}

void LoginWindow::setCredentials(const QString &user, const QString &password)
{
    user_->setText(user);
    password_->setText(password);
}

QString LoginWindow::serverUrl() const
{
    return server_->text().trimmed();
}

void LoginWindow::submit()
{
    if (user_->text().isEmpty() || password_->text().isEmpty()) {
        status_->setText(QStringLiteral("Nhập tài khoản và mật khẩu"));
        return;
    }
    button_->setEnabled(false);
    status_->setText(QStringLiteral("Đang đăng nhập..."));

    QJsonObject body;
    body.insert(QStringLiteral("username"), user_->text());
    body.insert(QStringLiteral("password"), password_->text());

    QNetworkRequest request(QUrl(server_->text().trimmed() + QStringLiteral("/api/login")));
    request.setHeader(QNetworkRequest::ContentTypeHeader, QStringLiteral("application/json"));
    QNetworkReply *reply = network_->post(request, QJsonDocument(body).toJson());
    connect(reply, &QNetworkReply::finished, this, [this, reply]() { finished(reply); });
}

void LoginWindow::finished(QNetworkReply *reply)
{
    const QByteArray body = reply->readAll();
    const int status = reply->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
    reply->deleteLater();

    const LoginResult result = parseLoginResponse(body, status);
    button_->setEnabled(true);
    if (!result.ok) {
        status_->setText(result.error);
        emit loginFailed(QStringLiteral("status=%1 err=%2 body=%3")
                             .arg(status)
                             .arg(reply->errorString())
                             .arg(QString::fromUtf8(body.left(200))));
        return;
    }
    status_->setText(QStringLiteral("Xin chào %1").arg(result.displayName));
    emit loggedIn(result.token, result.role, result.displayName);
}
