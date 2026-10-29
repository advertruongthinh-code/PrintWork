#pragma once

#include <QWidget>

class ApiClient;
class QLabel;
class QPushButton;
class QTableWidget;

class MainWindow : public QWidget
{
    Q_OBJECT

public:
    MainWindow(const QString &baseUrl, const QString &token, const QString &role,
               const QString &displayName, QWidget *parent = nullptr);

private slots:
    void refresh();
    void createOrder();
    void publishSelected();
    void completeSelected();

private:
    qint64 selectedId() const;
    void sendStatus(const QString &toStatus);

    ApiClient *api_ = nullptr;
    QString role_;
    QTableWidget *table_ = nullptr;
    QLabel *status_ = nullptr;
    QPushButton *createButton_ = nullptr;
    QPushButton *publishButton_ = nullptr;
    QPushButton *completeButton_ = nullptr;
};
