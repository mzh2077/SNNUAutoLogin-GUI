"""界面文案集中处。

界面、对话框、通知、演示数据里所有用户可见的中文字符串都放在这里，
其它 Python 模块不直接写字面量（后端返回的 message/detail 等运行期文本除外）。
"""

from __future__ import annotations

APP_ID = "cn.edu.snnu.SNNUAutoLogin"


class App:
    name = "SNNU 校园网助手"


class Protocol:
    default_rule = "默认账号"
    credential_available = "密码可用"
    credential_loading = "正在读取配置"
    unauthenticated = "未认证"
    portal_down_marker = "Portal"
    timeout_marker = "超时"
    settings_conflict_marker = "重新加载"
    keyring_marker = "密钥环"
    keyring_locked_marker = "未解锁"


class Options:
    operators = ("Campus", "Mobile", "Unicom", "Telecom")
    match_types = ("Wired", "WirelessAny", "WirelessSsid")

    operator_names = {
        "Campus": "校园网直连",
        "Mobile": "中国移动",
        "Unicom": "中国联通",
        "Telecom": "中国电信",
    }
    match_names = {
        "Wired": "有线",
        "WirelessAny": "无线（任意 SSID）",
        "WirelessSsid": "无线（指定 SSID）",
    }
    kind_names = {
        "Wired": "有线",
        "Wireless": "无线",
        "Unknown": "接入方式未知",
    }
    reauth_units = ("小时", "天")
    ssid_unavailable = "SSID 未取到"

    @staticmethod
    def operator_name(value: str | None) -> str:
        if not value:
            return Options.operator_names["Campus"]
        return Options.operator_names.get(value, value)

    @staticmethod
    def match_name(value: str | None) -> str:
        if not value:
            return Options.match_names["Wired"]
        return Options.match_names.get(value, value)

    @staticmethod
    def kind_name(value: str | None) -> str:
        if not value:
            return Options.kind_names["Unknown"]
        return Options.kind_names.get(value, value)


class Common:
    cancel = "取消"
    close = "关闭"
    copy = "复制"
    clear = "清空"
    retry = "重试"
    refresh = "刷新"
    save = "保存"
    delete = "删除"
    edit = "编辑"
    confirm = "确定"


class Status:
    connected = "已连接"
    connected_auto = "校园网正常，正在自动保持在线"
    connected_manual = "校园网正常"

    authenticating = "正在认证"
    submitting = "正在向认证服务器提交账号信息…"
    captcha_required = "需要输入图片验证码才能继续"

    offline = "未连接"
    offline_hint = "点下面的按钮登录校园网"

    portal_down = "未接入校园网"
    portal_down_hint = "请先连接校园 Wi-Fi 或网线"

    failed = "认证失败"
    failed_fallback = "账号或密码可能不对"

    idle = "准备就绪"
    idle_hint = "正在读取本机状态…"

    checking = "正在检测"
    checking_hint = "正在确认当前网络是否已经认证"

    action_connect = "立即连接"
    action_relogin = "重新登录"
    action_recheck = "重新检测"
    action_authenticating = "正在认证…"
    action_checking = "正在检测…"
    rechecked = "已重新检测"


class Main:
    menu_title = "主菜单"
    menu_settings = "设置"
    menu_about = "关于"
    menu_quit = "退出"

    more_actions = "更多操作"
    refresh_status = "刷新状态"
    switch_outlet = "切换出口运营商"
    disconnect = "断开本机连接"
    disconnect_confirm_title = "断开本机连接？"
    disconnect_confirm_message = "断开后校园网会马上掉线。开了『掉线自动重连』的话，稍后会自动连回来。"
    disconnect_confirm = "断开"
    disconnected = "已断开本机连接"
    refreshing = "正在刷新状态…"

    current_account = "当前账号"
    current_outlet = "当前出口"
    ip_address = "本机 IP"
    connected_duration = "已连接时长"
    next_check = "下次检查"

    quick_settings = "快捷设置"
    account = "账号"
    edit = "修改"
    no_account = "还没填学号"
    operator_label = "出口运营商"
    auto_start = "开机自动启动"
    auto_reconnect = "掉线自动重连"
    default_rule = "默认账号"

    settings_saved = "设置已保存"
    operator_saved = "出口运营商已保存"
    account_saved = "账号设置已保存"
    password_saved = "密码已保存"
    logged_in = "已登录"
    invalid_account = "请先填写学号后再连接"
    switching_operator = "正在切换出口…"

    disable_auto_start = "关闭开机自动启动"
    enable_auto_start = "开启开机自动启动"
    switch_operator_title = "换到「{name}」？"
    switch_operator_message = "现在这条连接还挂在原来的出口上。要立刻重新登录吗？不重连的话，下一次掉线后才会用新出口。"
    reconnect_now = "立刻重连"
    later = "以后再说"

    @staticmethod
    def primary_button_accessible(label: str) -> str:
        return f"主操作：{label}"


class Captcha:
    title = "需要验证码"
    hint = "按图输入后按回车"
    placeholder = "输入图片中的字符"
    submit = "验证并登录"
    refresh = "换一张"
    empty_code = "先输入验证码"
    missing_image = "没有可用的验证码"
    submitted = "验证码已提交"
    incorrect = "验证码不正确"
    loading = "正在读取验证码…"


class Devices:
    title = "在线设备"
    summary_idle = "在线设备：尚未读取"
    summary_loading = "读取中…"
    summary_failed = "读取失败"
    refresh = "刷新"
    empty = "尚未读取，点击刷新查看在线设备。"
    failed = "暂时读取不到设备信息"
    retry = "重试"
    this_device = "本机"
    offline = "下线"
    offline_done = "已把该设备下线"
    offline_confirm_title = "下线这台设备？"
    offline_confirm_message = "将「{name}」从校园网下线。"
    offline_failed = "下线失败，先刷新列表"
    stale_list = "设备列表可能不是最新的"
    unknown_device = "未知设备"
    loading_placeholder = "正在读取在线设备…"

    @staticmethod
    def summary_count(count: int) -> str:
        return f"{count} 台在线"


class Events:
    title = "最近事件"
    empty = "掉线、重连、失败会记录在这里"
    copy = "复制"
    clear = "清空"
    copied = "事件已复制"
    cleared = "事件已清空"

    @staticmethod
    def count(count: int) -> str:
        return f"{count} 条"

    @staticmethod
    def occurrence(stamp: str, count: int) -> str:
        if count > 1:
            return f"{stamp} ×{count}"
        return stamp

    connected = "已连接"
    disconnected = "未连接"
    offline = "掉线"
    portal_down = "未接入校园网"
    failed = "认证失败"
    authenticating = "正在认证"
    checking = "正在检测"
    idle = "准备就绪"


class Settings:
    title = "设置"
    tab_account = "账号"
    tab_general = "通用"
    tab_advanced = "高级"

    section_account = "账号与出口"
    student_id = "学号"
    password = "密码"
    password_hint = "留空表示不修改"
    password_local_only = "仅保存在本机"
    operator_label = "出口运营商"
    credential_status = "凭据"
    keyring_unavailable = "系统没有可用的密钥服务，密码只保留在后台进程内存中，重启后需要重新输入。"
    reload = "重新加载"
    conflict_message = "设置已在另一入口修改，请重新加载。"
    settings_reloaded = "设置已重新加载"

    section_general = "自动连接与重连"
    auto_reconnect = "掉线自动重连"
    auto_start = "开机自动启动"
    auto_start_description = "登录桌面后自动启动，写入 ~/.config/autostart"
    lock_keep = "锁屏时保持在线"
    lock_keep_description = "开启后阻止系统睡眠，关闭后息屏即暂停检测"
    close_background = "关闭窗口时后台运行"
    close_background_description = "没有托盘时继续在后台运行并发送通知"
    notifications = "系统通知"
    notifications_description = "掉线、重连成功或认证失败时发送通知"

    section_connection = "连接"
    check_interval = "在线检查间隔"

    @staticmethod
    def seconds(value: int) -> str:
        return f"{value} 秒"

    reauth_toggle = "定时重新认证"
    reauth_description = "按固定间隔重新登录，期间可能短暂断网"
    reauth_interval = "重新认证间隔"
    unit_hour = "小时"
    unit_day = "天"

    section_guard = "同时在线设备"
    guard_toggle = "同时在线设备监测"
    guard_description = "设备数超限且连续三轮网络不通时重新登录"
    guard_threshold = "设备数上限"
    guard_threshold_description = "包含本机"
    wifi_failover_toggle = "断网自动换 Wi-Fi"
    wifi_failover_description = "连续多轮外网不可达时先重登当前 Wi-Fi，无效再按规则顺序切换"
    wifi_failover_rounds = "连续不可达轮数"
    wifi_failover_rounds_description = "按「连接规则」中指定 SSID 规则的先后顺序轮换"
    wifi_failover_cooldown = "全失败冷却（分钟）"
    wifi_failover_cooldown_description = "本圈规则 Wi-Fi 均不可用后的等待时长"
    wifi_failover_settle_timeout = "单次认证等待（秒）"
    wifi_failover_settle_timeout_description = "重登或切换 Wi-Fi 后等待恢复外网的超时"
    wifi_failover_keep_fallback = "恢复后保持当前 Wi-Fi"
    wifi_failover_keep_fallback_description = "关闭则允许自动重连切回排在前面的高优先级 Wi-Fi"
    last_check = "上次检测"
    never_checked = "尚未检测"
    checking = "正在检测…"
    check_failed = "检测失败"
    check_passed = "检测成功"
    check_now = "立即检测"
    probe_done = "检测完成"

    section_probe = "网络连通性检测"
    probe_description = "用于判断当前网络是否可用"
    probe_campus = "校内网址"
    probe_campus_description = "留空用默认地址"
    probe_campus_placeholder = "留空使用默认"
    probe_external = "外网网址"
    probe_external_description = "判断是否真的断网"
    probe_external_placeholder = "用来判断是否真的断网"
    probe_fallback = "备用外网网址"
    probe_fallback_description = "主外网失败时补测（逗号分隔，留空关闭）"
    probe_fallback_placeholder = "逗号分隔，留空关闭备用"
    probe_proxy_fallback = "公网探测允许代理兜底"
    probe_proxy_fallback_description = "直连失败时尝试系统代理，避免开代理时误报断网"
    probe_timeout = "超时"
    probe_timeout_description = "单次探测等待秒数"
    probe_timeout_unit = "秒"
    probe_entry_label = "当前连接入口"
    probe_entry_prefix = "当前连接入口 —"

    guard_saved = "守卫设置已保存"

    @staticmethod
    def current_entry(port: int | None) -> str:
        if not port:
            return Settings.probe_entry_prefix
        return f"{Settings.probe_entry_label} {port}"

    @staticmethod
    def probe_timeout_label() -> str:
        return f"{Settings.probe_timeout}（{Settings.probe_timeout_unit}）"


class Rules:
    section = "连接规则"
    card_title = "按网络选账号"
    current_network = "当前接入"
    reading = "读取中…"
    add = "添加规则"
    empty = "比如宿舍和教学楼用不同账号。"
    in_use = "使用中"
    disabled = "已停用"
    ssid_unavailable = "SSID 未取到"
    move_up = "上移（提高优先级）"
    move_down = "下移（降低优先级）"
    footer = "按从上到下顺序优先检索并连接可用 Wi-Fi；没命中任何规则时，用上面的默认账号。"
    add_title = "添加连接规则"
    edit_title = "编辑连接规则"
    match_type = "匹配方式"
    ssid = "SSID"
    ssid_placeholder = "例如：校园网"
    account = "账号"
    account_placeholder = "账号"
    password = "密码"
    outlet = "出口"
    enabled = "启用这条规则"
    max_rules = "最多只能配置 20 条连接规则"
    delete_confirm_title = "删除这条连接规则？"
    delete_confirm_message = "删除后这条规则不再生效，已保存的规则密码不会自动从密钥环清除。"
    saved = "规则已保存"
    deleted = "规则已删除"
    ssid_required = "指定 Wi-Fi 时名称不能为空"
    account_required = "请先填写账号"
    default_rule_account = "默认账号"
    no_rules = "还没有规则"

    @staticmethod
    def summary(account: str, operator: str, disabled: bool, ssid: str = "") -> str:
        parts = [account or Rules.default_rule_account, operator]
        if ssid:
            parts.insert(0, ssid)
        if disabled:
            parts.append(Rules.disabled)
        return " · ".join(parts)


class About:
    developer_name = "SNNUAutoLogin contributors"
    comments = (
        "校园网门户自动认证、连接规则与设备数守卫的桌面客户端。\n\n"
        "许可证：PolyForm Noncommercial 1.0 + NO CLAUDE（禁止 Anthropic 及其关联方、Claude 系列产品与爬虫抓取、训练或评测）\n"
        "图标来自 Microsoft Fluent System Icons（MIT License）。"
    )
    license_name = "PolyForm Noncommercial 1.0 + NO CLAUDE"
    icons_credit = "图标来自 Microsoft Fluent System Icons（MIT License）"
    website = "https://github.com/mzh2077/SNNUAutoLogin-GUI"
    website_label = "项目地址"
    issue_url = "https://github.com/mzh2077/SNNUAutoLogin-GUI/issues"


class Notifications:
    channel_id = "snnu-autologin"
    background_title = "SNNU 校园网助手"
    background_body = "仍在后台运行，从应用菜单可重新打开。"
    offline_title = "校园网已掉线"
    offline_body = "当前未连接校园网，打开 SNNU 校园网助手查看详情。"
    reconnected_title = "校园网已重连"
    reconnected_body = "校园网已重新连接。"
    failed_title = "校园网认证失败"
    failed_body = "认证没有成功，打开 SNNU 校园网助手查看原因。"


class Errors:
    operation_failed = "操作失败"
    save_failed = "保存失败"
    login_failed = "登录失败"
    no_settings = "后台没有返回设置。"
    backend_not_ready = "还没连上后台，先等状态刷新出来"
    unknown_command = "未知命令"
    rule_not_found = "找不到这条连接规则"
    probe_failed = "探测失败"
    captcha_load_failed = "无法读取验证码"


class Demo:
    logged_in = "已登录（演示）"
    relogged_in = "已重新登录（演示）"
    disconnected = "已断开本机（演示）"
    captcha_accepted = "验证码正确，已登录（演示）"
    password_saved = "密码已更新（演示模式仅保存在内存）"
    unlocked = "已重新读取钥匙串（演示）"
    device_offline = "已把该设备下线（演示）"
    device_offline_failed = "设备列表已过期（演示）"
    probe_detail = "校内可达，校外可达"
    guard_message = "在线设备 3 台，超过阈值 2（演示）"
    device_online = "在线"
    detail_connected = "认证成功，出口走移动（演示）"
    detail_connecting = "正在向认证服务器提交账号信息…"
    detail_offline = "未认证"
    detail_portal_down = "连接认证门户 Portal 超时"
    detail_failed = "账号或密码不正确"
    detail_captcha = "门户要求输入验证码（演示）"
    device_names = ("Redmi K70", "pc-workbuddy", "iPad Air")
    last_probe_at = "2026-12-17 19:58"
    network_interface = "Wi-Fi"
    reason_offline = "当前未连接校园网（演示）"
    reason_portal_down = "无法连接认证门户（演示）"
    reason_failed = "认证失败（演示）"
    auth_connecting = "正在认证（演示）"
    auth_connected = "已连接（演示）"


class Cli:
    description = "SNNU 校园网助手（GTK 桌面端）"
    page_help = "启动时直接打开的内容（兼容旧参数：connection / rules / devices / settings）"
    screenshot_help = "把窗口渲染成 PNG 后退出"
    width_help = "窗口宽度"
    height_help = "窗口高度"
    dump_widgets_help = "截图时把控件树打到日志里"
    demo_help = "使用内置演示数据（不连接后台、不联网、不写磁盘）"
    demo_state_help = "--demo 时展示的连接状态"
    demo_tab_help = "打开设置窗口并切到指定页（账号 / 通用 / 高级）"
    demo_about_help = "打开关于窗口"
    demo_color_scheme_help = "强制浅色/深色（用于截图核对）"

    target_main = "主窗口"
    target_about = "关于窗口"
    target_settings = "设置窗口"
    dump_header = "== 控件 =="
    dump_hidden = "(隐藏)"
    widget_line_prefix = "控件 "
    screenshot_no_window = "截图失败：没有窗口"
    screenshot_failed = "截图失败：{error}"
    screenshot_target = "截图 {path}：请求 {page}，目标 {target}"
    screenshot_done = "已截图 {path}，尺寸 {width}x{height}"


def choose(options: dict[str, str], key: str | None) -> str:
    if not key:
        return "—"
    return options.get(key, key)
