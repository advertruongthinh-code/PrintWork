#pragma once

#include <QWidget>

class QLabel;

class MainWindow : public QWidget
{
    Q_OBJECT

public:
    MainWindow(const QString &role, const QString &displayName, QWidget *parent = nullptr);

private:
    QLabel *title_ = nullptr;
    QLabel *body_ = nullptr;
};
