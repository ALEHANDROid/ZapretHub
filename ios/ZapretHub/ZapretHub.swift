import UniformTypeIdentifiers
import SwiftUI
import Charts

@main
struct ZapretHubApp: App {
    var body: some Scene { WindowGroup { Dashboard() } }
}

struct Sample: Identifiable {
    let host: String
    let code: Int?
    let ms: Int?
    var id: String { host }
    var ok: Bool { code.map { (200..<300).contains($0) } ?? false }
    var status: String {
        guard let code, let ms else { return "Нет ответа" }
        return "HTTP \(code)  ·  \(ms) мс"
    }
}

struct Batch: Identifiable {
    let id = UUID()
    let date = Date()
    let samples: [Sample]
    var count: Int { samples.filter { $0.ok }.count }
    var mean: Int? {
        let times = samples.compactMap { $0.ms }
        return times.isEmpty ? nil : Int((Double(times.reduce(0,+)) / Double(times.count)).rounded())
    }
    var line: String {
        let duration = mean.map { "\($0) мс" } ?? "нет ответа"
        return "\(count) из 5  ·  " + duration
    }
}

final class NoRedirect: NSObject, URLSessionTaskDelegate {
    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

enum Probe {
    static let hosts = ["chatgpt.com","discord.com","www.youtube.com","www.twitch.tv","github.com"]
    static func run() async -> Batch {
        let config = URLSessionConfiguration.ephemeral
        config.httpShouldSetCookies = false
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.urlCache = nil
        config.timeoutIntervalForResource = 12
        let session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        return await withTaskGroup(of: Sample.self) { group in
            for host in hosts {
                group.addTask {
                    let start = ProcessInfo.processInfo.systemUptime
                    do {
                        let (_, response) = try await session.bytes(from: URL(string: "https://" + host + "/")!)
                        let elapsed = Int((ProcessInfo.processInfo.systemUptime - start) * 1000)
                        return Sample(host: host, code: (response as? HTTPURLResponse)?.statusCode, ms: elapsed)
                    } catch { return Sample(host: host, code: nil, ms: nil) }
                }
            }
            var values = [String: Sample]()
            for await result in group { values[result.host] = result }
            return Batch(samples: hosts.compactMap { values[$0] })
        }
    }
}

struct Dashboard: View {
    @State private var batches: [Batch] = []
    @State private var checking = false
    @State private var pro = false
    @State private var renewing = false
    @State private var exporting = false
    @State private var exportError = false
    @State private var showJournal = false
    @Environment(\.colorScheme) var theme
    private var accent: Color { theme == .dark ? .mint : .teal }
    private var csv: String {
        var lines = ["sample,mean_ms"]
        for (i,batch) in batches.enumerated() {
            let time = batch.mean.map { String($0) } ?? ""
            lines.append("\(i+1)," + time)
        }
        return lines.joined(separator: "\r\n") + "\r\n"
    }

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    Text("МОБИЛЬНАЯ ВЕРСИЯ  /  PREVIEW 02").font(.caption.bold()).foregroundStyle(accent)
                    Picker("Раздел", selection: $showJournal) {
                        Text("Обзор").tag(false)
                        Text("Журнал").tag(true)
                    }.pickerStyle(.segmented)
                    if showJournal {
                        if batches.isEmpty { Text("Пока нет замеров").foregroundStyle(.secondary) }
                        ForEach(batches.reversed()) { batch in
                            VStack(alignment: .leading, spacing: 8) {
                                Text(batch.date, style: .time).font(.caption)
                                Text(batch.line).bold()
                                rows(batch.samples)
                            }.panel()
                        }
                    } else { overview }
                    VStack(alignment: .leading, spacing: 10) {
                        Label("PRO  /  ДЕМО", systemImage: "chart.xyaxis.line").font(.caption.bold()).foregroundStyle(accent)
                        Text("149 ₽ в месяц").font(.title2.bold())
                        Text("Тестовая цена. В плане — ежемесячные обновления проверок. Сейчас доступны сводка и CSV.").font(.subheadline)
                        if pro {
                            Text(renewing ? "Демо активно · продление включено" : "Продление отменено · доступ до конца демопериода")
                            Button(renewing ? "Отменить демопродление" : "Возобновить демопродление") { renewing.toggle() }
                            Button("Завершить демопериод") { pro = false; renewing = false }
                        } else {
                            Button("Попробовать демо на этот сеанс") { pro = true; renewing = true }.buttonStyle(.borderedProminent)
                        }
                        Text("Покупка не оформляется. Списаний нет.").font(.footnote).foregroundStyle(.secondary)
                    }.panel()
                    if pro {
                        let total = batches.count * Probe.hosts.count
                        let ok = batches.reduce(0) { $0 + $1.count }
                        Text(total == 0 ? "Сводка появится после проверки" : "За сеанс · HTTP 2xx: \(ok) из \(total)").font(.headline)
                        Text("Экспорт среднего времени по последним 20 проверкам. Без адресов и идентификаторов.").font(.subheadline)
                        Button("Сохранить CSV") { exporting = true }
                            .buttonStyle(.bordered).disabled(batches.isEmpty || checking)
                    } else {
                        VStack(alignment: .leading, spacing: 6) {
                            Label("ПРИМЕР РЕКЛАМЫ", systemImage: "megaphone").font(.caption.bold())
                            Text("Здесь может быть партнёр проекта").font(.headline)
                            Text("Демонстрация без трекеров и внешних ссылок.").font(.footnote)
                        }.panel()
                    }
                    Text("Демо без покупок и подписок. История хранится в памяти до закрытия процесса.").font(.footnote).foregroundStyle(.secondary)
                }.padding()
            }
            .background(Color(uiColor: .systemGroupedBackground))
            .navigationTitle("ZapretHub")
            .fileExporter(isPresented: $exporting, document: CSVDocument(text: csv),
                          contentType: .commaSeparatedText, defaultFilename: "ZapretHub") { result in
                if case .failure = result { exportError = true }
            }
            .alert("Не удалось сохранить CSV", isPresented: $exportError) { Button("OK") {} }
        }
    }

    private var overview: some View {
        Group {
            VStack(alignment: .leading, spacing: 10) {
                Text("ОТВЕТЫ HTTP 2xx").font(.caption.bold()).foregroundStyle(.secondary)
                Text(checking ? "Проверяю…" : batches.last?.line ?? "Нет замеров").font(.title2.bold())
                Text("Среднее время ответа, мс").font(.caption)
                Chart {
                    ForEach(Array(batches.enumerated()), id: \.element.id) { index, batch in
                        if let ms = batch.mean {
                            BarMark(x: .value("Проверка", index + 1), y: .value("мс", ms))
                                .foregroundStyle(accent).cornerRadius(4)
                        }
                    }
                }.frame(height: 95)
            }.panel()
            rows(batches.last?.samples ?? Probe.hosts.map { Sample(host: $0, code: nil, ms: nil) }).panel()
            Button {
                checking = true
                Task {
                    let result = await Probe.run()
                    batches = Array((batches + [result]).suffix(20))
                    checking = false
                }
            } label: { Text("Проверить все").bold().frame(maxWidth: .infinity) }
            .buttonStyle(.borderedProminent).controlSize(.large).tint(.teal).disabled(checking)
            Text("По кнопке пять сайтов получат HTTPS-запрос и увидят ваш внешний IP. Без cookies и переходов. Код 2xx не гарантирует работу приложения.").font(.footnote).foregroundStyle(.secondary)
        }
    }

    private func rows(_ values: [Sample]) -> some View {
        VStack(spacing: 12) {
            ForEach(values) { sample in
                HStack {
                    Text(sample.host).font(.subheadline)
                    Spacer()
                    Text(batches.isEmpty ? "—" : sample.status).font(.caption.monospacedDigit())
                        .foregroundStyle(sample.ok ? accent : Color.secondary)
                }
            }
        }
    }
}

extension View {
    func panel() -> some View {
        padding(18).frame(maxWidth: .infinity, alignment: .leading)
            .background(Color(uiColor: .secondarySystemGroupedBackground), in: RoundedRectangle(cornerRadius: 20))
    }
}

struct CSVDocument: FileDocument {
    static var readableContentTypes: [UTType] { [.commaSeparatedText] }
    let text: String
    init(text: String) { self.text = text }
    init(configuration: ReadConfiguration) throws {
        text = String(decoding: configuration.file.regularFileContents ?? Data(), as: UTF8.self)
    }
    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper {
        FileWrapper(regularFileWithContents: Data(text.utf8))
    }
}
