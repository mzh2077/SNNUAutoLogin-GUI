import SwiftUI
import SNNUAutoLoginKit

struct ContentView: View {
    @EnvironmentObject private var model: AppModel

    private var page: Page {
        model.selectedPage ?? .connection
    }

    var body: some View {
        NavigationSplitView {
            List(selection: $model.selectedPage) {
                ForEach(Page.allCases, id: \.self) { item in
                    Label(item.title, systemImage: item.symbol)
                        .tag(Optional(item))
                }
            }
            .navigationSplitViewColumnWidth(min: 160, ideal: 180, max: 220)
        } detail: {
            VStack(spacing: 0) {
                if let banner = model.banner {
                    BannerBar(message: banner) {
                        model.dismissBanner()
                    }
                    Divider()
                }
                pageContent
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            .overlay(alignment: .bottom) {
                if let toast = model.toast {
                    ToastView(message: toast)
                        .transition(.move(edge: .bottom).combined(with: .opacity))
                }
            }
            .animation(.easeInOut(duration: 0.18), value: model.toast)
        }
        .navigationTitle(page.title)
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                StatusPill(title: model.stateLabel, color: Color(nsColor: model.stateColor))
            }
        }
        .frame(minWidth: 760, minHeight: 540)
        .task {
            model.start()
        }
    }

    @ViewBuilder
    private var pageContent: some View {
        switch page {
        case .connection:
            ConnectionPage()
        case .rules:
            RulesPage()
        case .devices:
            DevicesPage()
        case .settings:
            SettingsPage()
        }
    }
}
