#include "CreateOrderDialog.h"

#include <QDateTime>
#include <QDialogButtonBox>
#include <QFormLayout>
#include <QJsonObject>
#include <QLineEdit>
#include <QVBoxLayout>

CreateOrderDialog::CreateOrderDialog(QWidget *parent)
    : QDialog(parent)
{
    setWindowTitle(QStringLiteral("Tạo lệnh sản xuất"));
    customer_ = new QLineEdit(this);
    performerUsername_ = new QLineEdit(this);
    performerName_ = new QLineEdit(this);
    length_ = new QLineEdit(this);
    width_ = new QLineEdit(this);
    quantity_ = new QLineEdit(this);
    printer_ = new QLineEdit(this);
    material_ = new QLineEdit(this);
    path_ = new QLineEdit(QStringLiteral("MayIn/29.10.2026/banve.pdf"), this);

    auto *form = new QFormLayout;
    form->addRow(QStringLiteral("Khách hàng"), customer_);
    form->addRow(QStringLiteral("Tài khoản thực hiện"), performerUsername_);
    form->addRow(QStringLiteral("Tên hiển thị"), performerName_);
    form->addRow(QStringLiteral("Dài (mm)"), length_);
    form->addRow(QStringLiteral("Rộng (mm)"), width_);
    form->addRow(QStringLiteral("Số lượng"), quantity_);
    form->addRow(QStringLiteral("Máy in (id)"), printer_);
    form->addRow(QStringLiteral("Vật liệu (id)"), material_);
    form->addRow(QStringLiteral("Đường dẫn file"), path_);

    auto *buttons = new QDialogButtonBox(QDialogButtonBox::Ok | QDialogButtonBox::Cancel, this);
    connect(buttons, &QDialogButtonBox::accepted, this, &QDialog::accept);
    connect(buttons, &QDialogButtonBox::rejected, this, &QDialog::reject);

    auto *layout = new QVBoxLayout(this);
    layout->addLayout(form);
    layout->addWidget(buttons);
}

QJsonObject CreateOrderDialog::body() const
{
    QJsonObject object;
    object.insert(QStringLiteral("customer"), customer_->text());
    object.insert(QStringLiteral("performer_username"), performerUsername_->text());
    object.insert(QStringLiteral("performer_display_name"), performerName_->text());
    object.insert(QStringLiteral("received_at"),
                  QDateTime::currentDateTime().toMSecsSinceEpoch());
    object.insert(QStringLiteral("length_mm"), length_->text().toInt());
    object.insert(QStringLiteral("width_mm"), width_->text().toInt());
    object.insert(QStringLiteral("quantity"), quantity_->text().toInt());
    object.insert(QStringLiteral("printer_id"), printer_->text().toInt());
    object.insert(QStringLiteral("material_id"), material_->text().toInt());
    object.insert(QStringLiteral("file_rel_path"), path_->text());
    return object;
}
