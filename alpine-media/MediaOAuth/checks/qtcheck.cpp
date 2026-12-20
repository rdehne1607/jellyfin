// Exercise qBittorrent's asynchronous OAuth operations without starting a torrent session.
#include <QCoreApplication>
#include <QEventLoop>
#include <QSslConfiguration>
#include <QTimer>
#include <QUrlQuery>
#include <iostream>
#include "mediaoauth.h"

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    auto config = QSslConfiguration::defaultConfiguration();
    config.setCaCertificates(QSslCertificate::fromPath(qEnvironmentVariable("SSL_CERT_FILE")));
    QSslConfiguration::setDefaultConfiguration(config);
    auto check = [&app](auto start, bool expected)
    {
        QEventLoop loop;
        bool passed = false;
        QTimer::singleShot(0, &loop, [&]
        {
            start(&app, [&](bool result) { passed = (result == expected); loop.quit(); });
        });
        QTimer::singleShot(15000, &loop, &QEventLoop::quit);
        loop.exec();
        if (!passed)
            std::exit(1);
    };
    for (int i = 1; i < argc; i++)
    {
        QString token = QString::fromUtf8(argv[i]);
        check([&](auto owner, auto done) { MediaOAuth::authorize(owner, token, done); }, token == "valid");
    }
    QString cookie;
    QUrl url(MediaOAuth::loginUrl(cookie));
    QUrlQuery query(url);
    if (!url.isValid() || query.queryItemValue("code_challenge_method") != "S256")
        return 1;
    const auto value = cookie.section(';', 0, 0).section('=', 1);
    check([&](auto owner, auto done) { MediaOAuth::login(owner, value, "bad", "login-code", done); }, false);
    check([&](auto owner, auto done) { MediaOAuth::login(owner, value, query.queryItemValue("state").toUtf8(), "login-code", done); }, true);
    std::cout << "Qt token checks, state rejection and browser exchange passed\n";
}
