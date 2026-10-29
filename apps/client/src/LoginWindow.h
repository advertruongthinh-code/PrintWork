#pragma once

#include <QWidget>

class QLabel;
class QLineEdit;
class QNetworkAccessManager;
class QNetworkReply;
class QPushButton;

class LoginWindow : public QWidget
{
    Q_OBJECT

public:
    explicit LoginWindow(QWidget *parent = nullptr);

    /// Used by the offscreen smoke test; the normal UI types these in.
    void setCredentials(const QString &user, const QString &password);

    QString serverUrl() const;

signals:
    void loggedIn(const QString &token, const QString &role, const QString &displayName);
    void loginFailed(const QString &error);

private slots:
    void submit();
    void finished(QNetworkReply *reply);

private:
    QLineEdit *server_ = nullptr;
    QLineEdit *user_ = nullptr;
    QLineEdit *password_ = nullptr;
    QLabel *status_ = nullptr;
    QPushButton *button_ = nullptr;
    QNetworkAccessManager *network_ = nullptr;
};
