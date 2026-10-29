#include "MainWindow.h"

#include "api.h"

#include <QFont>
#include <QLabel>
#include <QVBoxLayout>

MainWindow::MainWindow(const QString &role, const QString &displayName, QWidget *parent)
    : QWidget(parent)
{
    const QString shell = shellForRole(role);
    const QString shellLabel = shell == QLatin1String("office")
        ? QStringLiteral("Văn phòng")
        : QStringLiteral("Xưởng");

    setWindowTitle(QStringLiteral("PrintWork - %1").arg(shellLabel));
    title_ = new QLabel(QStringLiteral("%1 - %2").arg(shellLabel, displayName), this);
    QFont font = title_->font();
    font.setPointSize(font.pointSize() + 4);
    title_->setFont(font);
    body_ = new QLabel(
        shell == QLatin1String("office")
            ? QStringLiteral("Tạo và phát hành lệnh, xem báo cáo tháng.")
            : QStringLiteral("Danh sách lệnh được giao, mở chi tiết và đổi trạng thái."),
        this);
    body_->setWordWrap(true);

    auto *layout = new QVBoxLayout(this);
    layout->addWidget(title_);
    layout->addWidget(body_);
    layout->addStretch();
}
