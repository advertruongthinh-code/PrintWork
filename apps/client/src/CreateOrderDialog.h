#pragma once

#include <QDialog>
#include <QJsonObject>

class QLineEdit;

class CreateOrderDialog : public QDialog
{
    Q_OBJECT

public:
    explicit CreateOrderDialog(QWidget *parent = nullptr);
    QJsonObject body() const;

private:
    QLineEdit *customer_ = nullptr;
    QLineEdit *performerUsername_ = nullptr;
    QLineEdit *performerName_ = nullptr;
    QLineEdit *length_ = nullptr;
    QLineEdit *width_ = nullptr;
    QLineEdit *quantity_ = nullptr;
    QLineEdit *printer_ = nullptr;
    QLineEdit *material_ = nullptr;
    QLineEdit *path_ = nullptr;
};
