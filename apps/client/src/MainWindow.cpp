#include "MainWindow.h"

#include "ApiClient.h"
#include "CreateOrderDialog.h"
#include "api.h"

#include <QHBoxLayout>
#include <QHeaderView>
#include <QJsonObject>
#include <QLabel>
#include <QPushButton>
#include <QTableWidget>
#include <QTableWidgetItem>
#include <QUuid>
#include <QVBoxLayout>

MainWindow::MainWindow(const QString &baseUrl, const QString &token, const QString &role,
                       const QString &displayName, QWidget *parent)
    : QWidget(parent)
    , api_(new ApiClient(baseUrl, token, this))
    , role_(role)
{
    const bool office = shellForRole(role) == QLatin1String("office");
    setWindowTitle(QStringLiteral("PrintWork - %1")
                       .arg(office ? QStringLiteral("Văn phòng") : QStringLiteral("Xưởng")));

    auto *title = new QLabel(QStringLiteral("%1 - %2")
                                 .arg(office ? QStringLiteral("Văn phòng")
                                             : QStringLiteral("Xưởng"),
                                      displayName),
                             this);
    table_ = new QTableWidget(0, 4, this);
    table_->setHorizontalHeaderLabels({QStringLiteral("Mã"), QStringLiteral("Khách hàng"),
                                       QStringLiteral("Người thực hiện"),
                                       QStringLiteral("Trạng thái")});
    table_->horizontalHeader()->setStretchLastSection(true);
    table_->setSelectionBehavior(QAbstractItemView::SelectRows);
    table_->setEditTriggers(QAbstractItemView::NoEditTriggers);

    auto *refreshButton = new QPushButton(QStringLiteral("Tải lại"), this);
    connect(refreshButton, &QPushButton::clicked, this, &MainWindow::refresh);

    auto *buttons = new QHBoxLayout;
    buttons->addWidget(refreshButton);
    if (office) {
        createButton_ = new QPushButton(QStringLiteral("Tạo lệnh"), this);
        publishButton_ = new QPushButton(QStringLiteral("Phát hành"), this);
        buttons->addWidget(createButton_);
        buttons->addWidget(publishButton_);
        connect(createButton_, &QPushButton::clicked, this, &MainWindow::createOrder);
        connect(publishButton_, &QPushButton::clicked, this, &MainWindow::publishSelected);
    } else {
        completeButton_ = new QPushButton(QStringLiteral("Hoàn thành"), this);
        buttons->addWidget(completeButton_);
        connect(completeButton_, &QPushButton::clicked, this, &MainWindow::completeSelected);
    }
    buttons->addStretch();

    status_ = new QLabel(this);
    status_->setWordWrap(true);

    auto *layout = new QVBoxLayout(this);
    layout->addWidget(title);
    layout->addLayout(buttons);
    layout->addWidget(table_);
    layout->addWidget(status_);

    refresh();
}

void MainWindow::refresh()
{
    api_->listOrders([this](bool ok, QVector<OrderRow> rows, QString error) {
        if (!ok) {
            status_->setText(QStringLiteral("Không tải được danh sách: %1").arg(error));
            return;
        }
        table_->setRowCount(rows.size());
        for (int index = 0; index < rows.size(); ++index) {
            const OrderRow &row = rows.at(index);
            auto *code = new QTableWidgetItem(row.code);
            code->setData(Qt::UserRole, row.id);
            table_->setItem(index, 0, code);
            table_->setItem(index, 1, new QTableWidgetItem(row.customer));
            table_->setItem(index, 2, new QTableWidgetItem(row.performer));
            table_->setItem(index, 3, new QTableWidgetItem(statusLabel(row.status)));
        }
        status_->setText(QStringLiteral("%1 lệnh").arg(rows.size()));
    });
}

qint64 MainWindow::selectedId() const
{
    const int row = table_->currentRow();
    if (row < 0) {
        return 0;
    }
    const QTableWidgetItem *item = table_->item(row, 0);
    return item ? item->data(Qt::UserRole).toLongLong() : 0;
}

void MainWindow::sendStatus(const QString &toStatus)
{
    const qint64 orderId = selectedId();
    if (orderId == 0) {
        status_->setText(QStringLiteral("Chọn một lệnh trước"));
        return;
    }
    QJsonObject payload;
    payload.insert(QStringLiteral("order_id"), orderId);
    payload.insert(QStringLiteral("to_status"), toStatus);

    QJsonObject envelope;
    envelope.insert(QStringLiteral("command_id"),
                    QUuid::createUuid().toString(QUuid::WithoutBraces));
    envelope.insert(QStringLiteral("type"), QStringLiteral("change_status"));
    envelope.insert(QStringLiteral("expected_status"), QStringLiteral("not_started"));
    envelope.insert(QStringLiteral("expected_published"), true);
    envelope.insert(QStringLiteral("payload"), payload);

    api_->command(envelope, [this](bool ok, QString error) {
        status_->setText(ok ? QStringLiteral("Đã cập nhật")
                            : QStringLiteral("Lỗi: %1").arg(error));
        if (ok) {
            refresh();
        }
    });
}

void MainWindow::completeSelected()
{
    sendStatus(QStringLiteral("done"));
}

void MainWindow::publishSelected()
{
    const qint64 orderId = selectedId();
    if (orderId == 0) {
        status_->setText(QStringLiteral("Chọn một lệnh nháp trước"));
        return;
    }
    QJsonObject payload;
    payload.insert(QStringLiteral("order_id"), orderId);

    QJsonObject envelope;
    envelope.insert(QStringLiteral("command_id"),
                    QUuid::createUuid().toString(QUuid::WithoutBraces));
    envelope.insert(QStringLiteral("type"), QStringLiteral("publish_order"));
    envelope.insert(QStringLiteral("expected_status"), QStringLiteral("not_started"));
    envelope.insert(QStringLiteral("expected_published"), false);
    envelope.insert(QStringLiteral("payload"), payload);

    api_->command(envelope, [this](bool ok, QString error) {
        status_->setText(ok ? QStringLiteral("Đã phát hành")
                            : QStringLiteral("Lỗi: %1").arg(error));
        if (ok) {
            refresh();
        }
    });
}

void MainWindow::createOrder()
{
    CreateOrderDialog dialog(this);
    if (dialog.exec() != QDialog::Accepted) {
        return;
    }
    api_->createDraft(dialog.body(), [this](bool ok, QString error) {
        status_->setText(ok ? QStringLiteral("Đã tạo nháp")
                            : QStringLiteral("Lỗi: %1").arg(error));
        if (ok) {
            refresh();
        }
    });
}
