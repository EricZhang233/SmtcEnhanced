// SPDX-License-Identifier: GPL-3.0-only
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <activation.h>
#include <ocidl.h>
#include <appmodel.h>
#include <robuffer.h>
#include <shellapi.h>
#include <shlobj.h>
#include <tlhelp32.h>
#undef GetCurrentTime
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Graphics.Imaging.h>
#include <winrt/Windows.Media.Control.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Data.h>
#include <winrt/Windows.UI.Xaml.Documents.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Media.Imaging.h>
#include <xamlom.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cwchar>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <optional>
#include <string>
#include <type_traits>
#include <vector>

#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "gdi32.lib")

// Windows XAML diagnostics setup follows the documented API and UWPSpy (GPL-3.0).
// The use of MediaTransportControlsRoot is based on Quick Settings Media Progress Bar
// by Peter2oo1 (GPL-3.0).

namespace xaml = winrt::Windows::UI::Xaml;
namespace controls = xaml::Controls;
namespace media = winrt::Windows::Media::Control;
namespace foundation = winrt::Windows::Foundation;
namespace markup = xaml::Markup;
using namespace std::chrono_literals;

namespace {

constexpr wchar_t AppId[] = L"SmtcEnhanced";
constexpr wchar_t WsaAppId[] = L"SmtcEnhanced.WSA";
constexpr wchar_t AirPlayAppId[] = L"SmtcEnhanced.AirPlay";
constexpr wchar_t AndroidRelay[] = L"Local\\SmtcEnhanced.Control.Android.14";
constexpr wchar_t AirPlayRelay[] = L"Local\\SmtcEnhanced.Control.AirPlay.14";
constexpr wchar_t ActiveEvent[] = L"Local\\SmtcEnhanced.QuickSettings.14.Active";
constexpr wchar_t OpenActivity[] = L"Local\\SmtcEnhanced.OpenActivity";
constexpr size_t IdentityFieldLength = 256;
constexpr size_t IdentityIconCapacity = 8192;
constexpr CLSID SiteId{0x79e86393, 0x1b8d, 0x4452, {0xa1, 0xda, 0x01, 0x6e, 0x76, 0xf2, 0x97, 0x42}};
HMODULE module;

std::wstring AttachmentName(DWORD processId)
{
    return L"Local\\SmtcEnhanced.QuickSettings.14." + std::to_wstring(processId);
}

bool IsAndroid(std::wstring_view appId)
{
    return appId == WsaAppId || appId == AppId;
}

bool SameAppId(std::wstring_view first, std::wstring_view second)
{
    return !first.empty() && first.size() == second.size() &&
        CompareStringOrdinal(first.data(), static_cast<int>(first.size()),
            second.data(), static_cast<int>(second.size()), TRUE) == CSTR_EQUAL;
}

bool CanActivateWindow(HWND window)
{
    return window && IsWindowVisible(window) && !(GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_NOACTIVATE);
}

// Read-only session lookup. Interface order and IDs match the Playhead interop
// already used by the managed bridge (see LICENSE.Playhead).
struct __declspec(uuid("431268cf-7477-4285-950b-6f892a944712")) MediaWindowSession : ::IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE get_SessionType(UINT* type) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_SourceAppId(PWSTR* id) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_SourceDeviceId(PWSTR* id) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_RenderDeviceId(PWSTR* id) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_HWND(HWND* window) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_PID(DWORD* pid) = 0;
};

struct __declspec(uuid("3b6a7908-ce07-4ba9-878c-6e4a15db5e5b")) MediaWindowSessionManager : ::IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE get_Count(ULONG64* count) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_CurrentSession(::IUnknown** session) = 0;
    virtual HRESULT STDMETHODCALLTYPE AddSession(UINT type, HWND window, DWORD pid, PCWSTR appId,
        PCWSTR sourceDevice, PCWSTR renderDevice, PCWSTR source, ::IUnknown* control, ::IUnknown* connection,
        BOOL current, HANDLE process) = 0;
    virtual HRESULT STDMETHODCALLTYPE RemoveSession(::IUnknown* info) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetSessions(DWORD* count, ::IUnknown*** sessions) = 0;
};

HWND SessionWindow(std::wstring_view appId)
{
    constexpr CLSID managerId{0xbcbb9860, 0xc012, 0x4ad7, {0xa9, 0x38, 0x6e, 0x33, 0x7a, 0xe6, 0xab, 0xa5}};
    winrt::com_ptr<MediaWindowSessionManager> manager;
    if (FAILED(CoCreateInstance(managerId, nullptr, CLSCTX_LOCAL_SERVER | CLSCTX_NO_CODE_DOWNLOAD,
            IID_PPV_ARGS(manager.put())))) return nullptr;
    DWORD count{};
    ::IUnknown** sessions{};
    if (FAILED(manager->GetSessions(&count, &sessions)) || !sessions) return nullptr;
    auto release = [count](::IUnknown** entries) noexcept {
        for (DWORD index = 0; index < count; ++index) {
            if (entries[index]) entries[index]->Release();
        }
        CoTaskMemFree(entries);
    };
    std::unique_ptr<::IUnknown*, decltype(release)> owned(sessions, release);
    HWND match{};
    for (DWORD index = 0; index < count; ++index) {
        winrt::com_ptr<MediaWindowSession> session;
        if (!sessions[index] || FAILED(sessions[index]->QueryInterface(IID_PPV_ARGS(session.put())))) continue;
        PWSTR value{};
        const auto result = session->get_SourceAppId(&value);
        std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> id(value, CoTaskMemFree);
        if (FAILED(result) || !id || !SameAppId(appId, id.get())) continue;
        HWND window{};
        DWORD sessionPid{}, windowPid{};
        if (FAILED(session->get_HWND(&window)) || FAILED(session->get_PID(&sessionPid)) || !window) continue;
        window = GetAncestor(window, GA_ROOT);
        if (!CanActivateWindow(window)) continue;
        GetWindowThreadProcessId(window, &windowPid);
        if (!windowPid || windowPid != sessionPid) continue;
        if (match && match != window) return nullptr;
        match = window;
    }
    return match;
}

bool WindowMatchesApp(HWND window, std::wstring_view appId, bool allowExecutable)
{
    constexpr PROPERTYKEY appIdKey{{0x9f4c2855, 0x9f79, 0x4b39,
        {0xa8, 0xd0, 0xe1, 0xd4, 0x2d, 0xe1, 0xd5, 0xf3}}, 5};
    winrt::com_ptr<IPropertyStore> store;
    if (SUCCEEDED(SHGetPropertyStoreForWindow(window, IID_PPV_ARGS(store.put())))) {
        PROPVARIANT value{};
        const auto result = store->GetValue(appIdKey, &value);
        const bool hasId = SUCCEEDED(result) && value.vt == VT_LPWSTR && value.pwszVal && *value.pwszVal;
        const bool matches = hasId && SameAppId(appId, value.pwszVal);
        PropVariantClear(&value);
        if (hasId) return matches;
    }
    DWORD pid{};
    GetWindowThreadProcessId(window, &pid);
    winrt::handle process(pid ? OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid) : nullptr);
    if (!process) return false;
    wchar_t identity[256]{};
    UINT32 length = ARRAYSIZE(identity);
    if (GetApplicationUserModelId(process.get(), &length, identity) == ERROR_SUCCESS)
        return SameAppId(appId, identity);
    if (!allowExecutable || appId.size() <= 4 || !SameAppId(appId.substr(appId.size() - 4), L".exe")) return false;
    wchar_t path[32768];
    DWORD pathLength = ARRAYSIZE(path);
    if (!QueryFullProcessImageNameW(process.get(), 0, path, &pathLength)) return false;
    std::wstring_view executable(path, pathLength);
    if (appId.find_first_of(L"\\/") == std::wstring_view::npos)
        executable.remove_prefix(executable.find_last_of(L"\\/") + 1);
    return SameAppId(appId, executable);
}

HWND ExistingAppWindow(std::wstring_view appId, bool allowExecutable)
{
    struct Search {
        std::wstring_view appId;
        bool allowExecutable;
        HWND match;
    } search{appId, allowExecutable, nullptr};
    if (appId.empty()) return nullptr;
    EnumWindows([](HWND window, LPARAM parameter) noexcept -> BOOL {
        auto& search = *reinterpret_cast<Search*>(parameter);
        if (!CanActivateWindow(window) || GetWindow(window, GW_OWNER) ||
            !WindowMatchesApp(window, search.appId, search.allowExecutable)) return TRUE;
        search.match = window;
        return FALSE;
    }, reinterpret_cast<LPARAM>(&search));
    return search.match;
}

bool ActivateExistingWindow(HWND window)
{
    if (!CanActivateWindow(window)) return false;
    if (IsIconic(window)) ShowWindowAsync(window, SW_RESTORE);
    if (!SetForegroundWindow(window)) {
        FLASHWINFO flash{sizeof(flash), window, FLASHW_TRAY, 2, 0};
        FlashWindowEx(&flash);
    }
    return true;
}

void SetButtonEnabled(controls::Primitives::ButtonBase const& button, bool enabled)
{
    button.IsEnabled(enabled);
    if (auto icon = button.Content().try_as<controls::FontIcon>()) icon.Opacity(enabled ? 1.0 : 0.48);
}

winrt::com_ptr<IShellItem> FindWindowsApp(winrt::hstring const& appId)
{
    winrt::com_ptr<IShellItem> item;
    if (std::wstring_view(appId).find_first_of(L"\\/:\r\n") == std::wstring_view::npos)
        SHCreateItemInKnownFolder(FOLDERID_AppsFolder, 0, appId.c_str(), IID_PPV_ARGS(item.put()));
    return item;
}

struct IconPixels {
    int width{};
    int height{};
    std::vector<uint8_t> bgra;
};

IconPixels ReadShellIcon(winrt::hstring const& appId)
{
    auto item = FindWindowsApp(appId);
    auto images = item.try_as<IShellItemImageFactory>();
    HBITMAP bitmap{};
    if (!images || FAILED(images->GetImage({48, 48}, SIIGBF_ICONONLY, &bitmap))) return {};
    auto bitmapCleanup = std::unique_ptr<std::remove_pointer_t<HBITMAP>, decltype(&DeleteObject)>(bitmap, DeleteObject);
    DIBSECTION dib{};
    const auto bytesRead = GetObjectW(bitmap, sizeof(dib), &dib);
    const auto& size = dib.dsBm;
    if (!bytesRead || size.bmWidth <= 0 || size.bmHeight <= 0 ||
        size.bmWidth > 512 || size.bmHeight > 512) return {};
    IconPixels icon{size.bmWidth, size.bmHeight, std::vector<uint8_t>(4ull * size.bmWidth * size.bmHeight)};
    if (bytesRead == sizeof(dib) && size.bmBits && size.bmBitsPixel == 32) {
        const auto bits = static_cast<uint8_t const*>(size.bmBits);
        for (int y = 0; y < icon.height; ++y) {
            auto row = dib.dsBmih.biHeight < 0 ? y : icon.height - 1 - y;
            std::memcpy(icon.bgra.data() + 4ull * y * icon.width, bits + row * size.bmWidthBytes, 4ull * icon.width);
        }
        return icon;
    }
    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = icon.width;
    info.bmiHeader.biHeight = -icon.height;
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    auto dc = GetDC(nullptr);
    if (!dc) return {};
    auto rows = GetDIBits(dc, bitmap, 0, icon.height, icon.bgra.data(), &info, DIB_RGB_COLORS);
    ReleaseDC(nullptr, dc);
    if (rows != icon.height) return {};
    if (size.bmBitsPixel < 32) {
        for (size_t offset = 3; offset < icon.bgra.size(); offset += 4) icon.bgra[offset] = 255;
    }
    return icon;
}

IconPixels CropIcon(IconPixels const& icon)
{
    int left = icon.width, top = icon.height, right = 0, bottom = 0;
    for (int y = 0; y < icon.height; ++y) {
        for (int x = 0; x < icon.width; ++x) {
            if (icon.bgra[4ull * (y * icon.width + x) + 3] < 24) continue;
            left = std::min(left, x);
            top = std::min(top, y);
            right = std::max(right, x + 1);
            bottom = std::max(bottom, y + 1);
        }
    }
    if (right <= left || bottom <= top) return {};
    IconPixels cropped{right - left, bottom - top, std::vector<uint8_t>(4ull * (right - left) * (bottom - top))};
    const size_t stride = 4ull * cropped.width;
    for (int y = 0; y < cropped.height; ++y)
        std::memcpy(cropped.bgra.data() + y * stride, icon.bgra.data() + 4ull * ((top + y) * icon.width + left), stride);
    return cropped;
}

struct IdentitySnapshot {
    std::wstring title;
    std::vector<uint8_t> icon;
    std::wstring packageId;
};

IdentitySnapshot ReadCardIdentity(winrt::hstring const& appId)
{
    const std::wstring name = L"Local\\" + std::wstring(appId) + L".CardIdentity.3";
    winrt::handle mapping(OpenFileMappingW(FILE_MAP_READ, FALSE, name.c_str()));
    winrt::handle gate(OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, (name + L".Lock").c_str()));
    if (!mapping || !gate) return {};
    std::array<wchar_t, 3 * IdentityFieldLength> fields{};
    const auto size = sizeof(wchar_t) * fields.size();
    std::array<uint8_t, IdentityIconCapacity> icon{};
    uint32_t iconSize{};
    const auto data = static_cast<uint8_t const*>(MapViewOfFile(mapping.get(), FILE_MAP_READ, 0, 0,
        size + sizeof(iconSize) + icon.size()));
    if (!data) return {};
    const auto result = WaitForSingleObject(gate.get(), 0);
    if (result == WAIT_OBJECT_0) {
        std::memcpy(fields.data(), data, size);
        std::memcpy(&iconSize, data + size, sizeof(iconSize));
        if (iconSize <= icon.size()) std::copy_n(data + size + sizeof(iconSize), iconSize, icon.begin());
        else iconSize = 0;
    }
    if (result == WAIT_OBJECT_0 || result == WAIT_ABANDONED) ReleaseMutex(gate.get());
    UnmapViewOfFile(data);
    fields[IdentityFieldLength - 1] = L'\0';
    fields[2 * IdentityFieldLength - 1] = L'\0';
    fields.back() = L'\0';
    std::wstring title(fields.data());
    if (!title.empty() && fields[IdentityFieldLength]) {
        title += L" \u00b7 ";
        title += fields.data() + IdentityFieldLength;
    }
    return {std::move(title), {icon.begin(), icon.begin() + iconSize}, fields.data() + 2 * IdentityFieldLength};
}

std::wstring FormatTime(double seconds)
{
    auto total = static_cast<int64_t>(std::max(0.0, seconds));
    auto minutes = std::to_wstring(total / 60);
    auto remainder = total % 60;
    return minutes + (remainder < 10 ? L":0" : L":") + std::to_wstring(remainder);
}

void SetCardText(controls::TextBlock const& block, std::wstring_view text)
{
    auto isChinese = [](wchar_t ch) {
        return (ch >= 0x2e80 && ch <= 0x9fff) || (ch >= 0xf900 && ch <= 0xfaff)
            || (ch >= 0xff00 && ch <= 0xffef);
    };
    auto inlines = block.Inlines();
    inlines.Clear();
    for (size_t start = 0; start < text.size();) {
        const bool chinese = isChinese(text[start]);
        size_t end = start + 1;
        while (end < text.size() && isChinese(text[end]) == chinese) ++end;
        xaml::Documents::Run run;
        run.FontFamily(xaml::Media::FontFamily{chinese ? L"Microsoft YaHei" : L"Segoe UI Variable Text"});
        run.Text(winrt::hstring{text.substr(start, end - start)});
        inlines.Append(run);
        start = end;
    }
}

void UpdateTrackTooltip(controls::TextBlock const& block)
{
    if (!block.IsTextTrimmed()) {
        controls::ToolTipService::SetToolTip(block, nullptr);
        return;
    }

    controls::TextBlock fullText;
    fullText.TextWrapping(xaml::TextWrapping::Wrap);
    fullText.MaxWidth(320);
    SetCardText(fullText, block.Text());
    controls::ToolTipService::SetToolTip(block, fullText);
}

void SetTrackText(controls::TextBlock const& block, std::wstring_view text)
{
    if (block.Text() == text) return;
    SetCardText(block, text);
    UpdateTrackTooltip(block);
}

winrt::hstring IconGlyph(controls::Symbol symbol)
{
    const wchar_t glyph = static_cast<wchar_t>(symbol);
    return winrt::hstring{std::wstring_view{&glyph, 1}};
}

controls::FontIcon CardIcon(winrt::hstring const& glyph, double size)
{
    controls::FontIcon icon;
    icon.FontFamily(xaml::Media::FontFamily{L"Segoe Fluent Icons"});
    icon.FontSize(size);
    icon.Glyph(glyph);
    return icon;
}

controls::FontIcon CardIcon(controls::Symbol symbol, double size)
{
    return CardIcon(IconGlyph(symbol), size);
}

markup::IXamlMetadataProvider CardMetadata()
{
    auto controlCenter = GetModuleHandleW(L"ControlCenter.dll");
    if (!controlCenter) return nullptr;
    using GetFactory = HRESULT (WINAPI*)(HSTRING, ::IActivationFactory**);
    auto getFactory = reinterpret_cast<GetFactory>(GetProcAddress(controlCenter, "DllGetActivationFactory"));
    if (!getFactory) return nullptr;
    winrt::hstring name{L"ControlCenter.XamlMetaDataProvider"};
    foundation::IActivationFactory factory{nullptr};
    if (FAILED(getFactory(static_cast<HSTRING>(winrt::get_abi(name)),
            reinterpret_cast<::IActivationFactory**>(winrt::put_abi(factory))))) return nullptr;
    return factory.ActivateInstance<markup::IXamlMetadataProvider>();
}

// Read-only prefix of ControlCenter.IMediaTransportControlsViewModel. The IID
// and method order come from the Microsoft symbols for ControlCenter.dll.
// QueryInterface must succeed before calling the selected-card identity getter.
struct __declspec(uuid("C33A5A67-032D-59C6-8B75-1A2F7FD12C2A")) CardViewModel : ::IInspectable
{
    virtual HRESULT STDMETHODCALLTYPE Startup() = 0;
    virtual HRESULT STDMETHODCALLTYPE Shutdown() = 0;
    virtual HRESULT STDMETHODCALLTYPE get_IsMediaTransportControlsSessionAvailable(bool* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE put_IsMediaTransportControlsSessionAvailable(bool value) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_CurrentSourceAppId(HSTRING* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE put_CurrentSourceAppId(HSTRING value) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_CurrentSession(::IInspectable** value) = 0;
    virtual HRESULT STDMETHODCALLTYPE put_CurrentSession(::IInspectable* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_CanSwitchSessions(bool* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE get_SwitchCurrentSessionToNextCommand(::IInspectable** value) = 0;
};

class Card : public std::enable_shared_from_this<Card>
{
public:
    explicit Card(controls::Grid const& root) : root_(winrt::make_weak(root)) {}

    void Start()
    {
        timer_.Interval(250ms);
        timer_.Tick([weak = weak_from_this()](auto const&, auto const&) noexcept {
            if (auto self = weak.lock()) self->Refresh();
        });
        if (auto root = root_.get()) {
            root.Loaded([weak = weak_from_this()](auto const&, auto const&) noexcept {
                if (auto self = weak.lock()) self->Refresh();
            });
        }
        Refresh();
        timer_.Start();
    }

    void Stop() noexcept
    {
        try {
            timer_.Stop();
            ResetSource();
        } catch (...) {}
    }

private:
    void Refresh() noexcept
    {
        if (refreshing_) return;
        refreshing_ = true;
        try { Tick(); }
        catch (...) { try { RemoveControls(); } catch (...) {} }
        refreshing_ = false;
    }

    void QueueRefresh()
    {
        auto root = root_.get();
        if (!root || refreshQueued_) return;
        root.Dispatcher().RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, [weak = weak_from_this()] {
            if (auto self = weak.lock()) {
                self->refreshQueued_ = false;
                self->Refresh();
            }
        });
        refreshQueued_ = true;
    }

    struct LayoutValue {
        xaml::FrameworkElement element;
        xaml::DependencyProperty property;
        foundation::IInspectable local;
        xaml::Data::Binding binding;
    };

    void SetLayout(xaml::FrameworkElement const& element, xaml::DependencyProperty const& property,
        foundation::IInspectable const& value)
    {
        auto expression = element.GetBindingExpression(property);
        layoutValues_.push_back({element, property, element.ReadLocalValue(property),
            expression ? expression.ParentBinding() : nullptr});
        element.SetValue(property, value);
    }

    void SizeToContent(xaml::FrameworkElement const& element)
    {
        SetLayout(element, xaml::FrameworkElement::HeightProperty(),
            winrt::box_value(std::numeric_limits<double>::quiet_NaN()));
        SetLayout(element, xaml::FrameworkElement::MinHeightProperty(), winrt::box_value(0.0));
        SetLayout(element, xaml::FrameworkElement::VerticalAlignmentProperty(),
            winrt::box_value(xaml::VerticalAlignment::Top));
    }

    void RemoveControls(bool restoreLayout = true)
    {
        if (auto region = panelHost_.get(); region && panel_) {
            unsigned index{};
            if (region.Children().IndexOf(panel_, index)) region.Children().RemoveAt(index);
        }
        if (restoreLayout) {
            for (auto it = layoutValues_.rbegin(); it != layoutValues_.rend(); ++it) {
                try {
                    if (it->binding) it->element.SetBinding(it->property, it->binding);
                    else if (it->local == xaml::DependencyProperty::UnsetValue()) it->element.ClearValue(it->property);
                    else it->element.SetValue(it->property, it->local);
                } catch (winrt::hresult_error const&) {}
            }
            layoutValues_.clear();
            layoutMounted_ = false;
        }
        panelHost_ = {};
        panel_ = nullptr;
        artworkKey_.clear();
        appIcon_.clear();
        metadataAt_ = {};
        slider_ = nullptr;
        elapsedTime_ = durationTime_ = nullptr;
        relay_ = nullptr;
        windowsApp_ = nullptr;
        mounted_.close();
        pendingSeek_.reset();
    }

    void ResetSource()
    {
        if (identityChanged_.value) {
            if (auto source = source_.try_as<xaml::Data::INotifyPropertyChanged>()) source.PropertyChanged(identityChanged_);
            identityChanged_ = {};
        }
        model_ = nullptr;
        source_ = nullptr;
        sourceHost_ = {};
        session_ = nullptr;
        selectedItem_ = nullptr;
        sourceId_ = winrt::hstring{};
        RemoveControls();
    }

    bool SelectSource(controls::Grid const& root)
    {
        if (HasBoundSource()) return true;
        if (source_) ResetSource();
        xaml::DependencyObject node = root;
        for (unsigned depth = 0; node && depth < 8; ++depth, node = xaml::Media::VisualTreeHelper::GetParent(node)) {
            auto element = node.try_as<xaml::FrameworkElement>();
            if (!element || winrt::get_class_name(element) != L"ControlCenter.MediaTransportControls") continue;
            if (!viewModelMember_) {
                auto metadata = CardMetadata();
                if (!metadata) return false;
                auto type = metadata.GetXamlType(L"ControlCenter.MediaTransportControls");
                if (!type) return false;
                viewModelMember_ = type.GetMember(L"ViewModel");
            }
            if (!viewModelMember_) return false;
            auto source = viewModelMember_.GetValue(element);
            if (!source) return false;
            auto model = source.try_as<CardViewModel>();
            if (!model) return false;
            source_ = source;
            sourceHost_ = winrt::make_weak(element);
            model_ = std::move(model);
            if (auto notifications = source.try_as<xaml::Data::INotifyPropertyChanged>()) {
                identityChanged_ = notifications.PropertyChanged([weak = weak_from_this()](auto const&, auto const&) noexcept {
                    try {
                        if (auto self = weak.lock(); self && !self->OwnsCard()) self->QueueRefresh();
                    } catch (...) {}
                });
            }
            return true;
        }
        return false;
    }

    bool HasBoundSource() const noexcept
    {
        try {
            auto host = sourceHost_.get();
            return model_ && host && viewModelMember_.GetValue(host) == source_;
        } catch (winrt::hresult_error const&) {
            return false;
        }
    }

    winrt::hstring SelectedSource()
    {
        if (!HasBoundSource()) return {};
        winrt::hstring identity;
        auto result = model_->get_CurrentSourceAppId(reinterpret_cast<HSTRING*>(winrt::put_abi(identity)));
        return SUCCEEDED(result) ? identity : winrt::hstring{};
    }

    foundation::IInspectable SelectedItem()
    {
        foundation::IInspectable item{nullptr};
        if (model_) model_->get_CurrentSession(reinterpret_cast<::IInspectable**>(winrt::put_abi(item)));
        return item;
    }

    bool OwnsCard()
    {
        return !selectionChanged_ && SelectedSource() == sourceId_ && SelectedItem() == selectedItem_
            && winrt::handle(OpenEventW(SYNCHRONIZE, FALSE, ActiveEvent));
    }

    bool IsAirPlay() const { return sourceId_ == AirPlayAppId; }

    wchar_t const* RelayName() const
    {
        if (IsAirPlay()) return AirPlayRelay;
        return IsAndroid(sourceId_) ? AndroidRelay : nullptr;
    }

    void Tick()
    {
        auto root = root_.get();
        if (!root) {
            Stop();
            return;
        }
        if (!root.XamlRoot()) return;
        winrt::handle active(OpenEventW(SYNCHRONIZE, FALSE, ActiveEvent));
        if (!active) {
            if (source_ || panel_) ResetSource();
            return;
        }
        winrt::hstring selected;
        try { if (SelectSource(root)) selected = SelectedSource(); }
        catch (winrt::hresult_error const&) { if (source_) ResetSource(); }
        const auto item = SelectedItem();
        if (selected != sourceId_ || item != selectedItem_) {
            sourceId_ = selected;
            selectedItem_ = item;
            selectionChanged_ = true;
        }
        if (!manager_ && !selected.empty()) {
            try { RequestSessionManager(root.Dispatcher()); }
            catch (winrt::hresult_error const&) { managerRetryAt_ = std::chrono::steady_clock::now() + 2s; }
        }
        const bool hadSession = static_cast<bool>(session_);
        try { FindSession(); } catch (...) { session_ = nullptr; }
        if (hadSession != static_cast<bool>(session_)) selectionChanged_ = true;
        if (selectionChanged_ && panel_) RemoveControls(false);
        if (!panel_ && !AddControls(root)) {
            RemoveControls();
            return;
        }
        selectionChanged_ = false;
        UpdateControls(root);
        if (!mounted_ && panel_.ActualHeight() > 0 && root.Visibility() == xaml::Visibility::Collapsed) {
            auto name = AttachmentName(GetCurrentProcessId()) + L".Card";
            mounted_.attach(CreateEventW(nullptr, TRUE, TRUE, name.c_str()));
        }
    }

    bool FindSession()
    {
        session_ = nullptr;
        if (auto selected = selectedItem_.try_as<media::GlobalSystemMediaTransportControlsSession>();
            selected && (sourceId_.empty() || selected.SourceAppUserModelId() == sourceId_)) {
            session_ = selected;
            return true;
        }
        if (!manager_ || sourceId_.empty()) return false;
        // The public API identifies sources at app level. A duplicate app ID
        // without a typed selected session could route commands to another player.
        for (auto const& item : manager_.GetSessions()) {
            if (item.SourceAppUserModelId() != sourceId_) continue;
            if (session_) {
                session_ = nullptr;
                return false;
            }
            session_ = item;
        }
        return session_ != nullptr;
    }

    void RequestSessionManager(winrt::Windows::UI::Core::CoreDispatcher const& dispatcher)
    {
        if (requestingManager_ || std::chrono::steady_clock::now() < managerRetryAt_) return;
        auto operation = media::GlobalSystemMediaTransportControlsSessionManager::RequestAsync();
        managerRetryAt_ = std::chrono::steady_clock::now() + 2s;
        requestingManager_ = true;
        operation.Completed([weak = weak_from_this(), dispatcher](auto const& result, auto status) noexcept {
            try {
                auto manager = status == foundation::AsyncStatus::Completed ? result.GetResults() : nullptr;
                dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal, [weak, manager] {
                    if (auto self = weak.lock()) {
                        self->manager_ = manager;
                        self->requestingManager_ = false;
                        self->Refresh();
                    }
                });
            } catch (...) {}
        });
    }

    controls::Button IconButton(winrt::hstring const& glyph, wchar_t const* name, bool primary = false)
    {
        controls::Button button;
        button.Content(CardIcon(glyph, 16));
        if (!primary) {
            button.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Colors::Transparent()});
            button.BorderThickness(xaml::Thickness{0, 0, 0, 0});
        }
        button.Padding(xaml::Thickness{0, 0, 0, 0});
        button.MinWidth(0);
        button.MinHeight(0);
        button.Width(primary ? 42 : 34);
        button.Height(34);
        button.VerticalAlignment(xaml::VerticalAlignment::Center);
        xaml::Automation::AutomationProperties::SetName(button, name);
        return button;
    }

    controls::Button IconButton(controls::Symbol symbol, wchar_t const* name, bool primary = false)
    {
        return IconButton(IconGlyph(symbol), name, primary);
    }

    bool AddControls(controls::Grid const& root)
    {
        auto region = xaml::Media::VisualTreeHelper::GetParent(root).try_as<controls::Grid>();
        if (!region) return false;

        controls::Grid panel;
        panel.Name(L"SmtcEnhancedQuickSettings");
        panel.UseLayoutRounding(true);
        panel.Margin(xaml::Thickness{16, 12, 16, 10});
        for (int i = 0; i < 2; ++i) {
            controls::RowDefinition row;
            row.Height(xaml::GridLength{1, xaml::GridUnitType::Auto});
            panel.RowDefinitions().Append(row);
        }

        controls::Grid header;
        constexpr double switchSize = 24;
        header.Height(switchSize);
        controls::ColumnDefinition logoColumn;
        logoColumn.Width(xaml::GridLength{24, xaml::GridUnitType::Pixel});
        header.ColumnDefinitions().Append(logoColumn);
        controls::ColumnDefinition sourceColumn;
        sourceColumn.Width(xaml::GridLength{1, xaml::GridUnitType::Star});
        header.ColumnDefinitions().Append(sourceColumn);
        controls::ColumnDefinition switchColumn;
        switchColumn.Width(xaml::GridLength{switchSize, xaml::GridUnitType::Pixel});
        header.ColumnDefinitions().Append(switchColumn);
        controls::Grid logo;
        logo.Width(18);
        logo.Height(18);
        logo.HorizontalAlignment(xaml::HorizontalAlignment::Left);
        appLogo_ = controls::Image{};
        logoFallback_ = CardIcon(controls::Symbol::MusicInfo, 15);
        logo.Children().Append(logoFallback_);
        logo.Children().Append(appLogo_);
        header.Children().Append(logo);
        sourceTitle_ = controls::TextBlock{};
        sourceTitle_.FontSize(12);
        sourceTitle_.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        sourceTitle_.VerticalAlignment(xaml::VerticalAlignment::Center);
        if (RelayName())
            SetCardText(sourceTitle_, IsAirPlay() ? L"SmtcEnhanced \u00b7 AirPlay" : L"SmtcEnhanced \u00b7 Android");
        else if (!sourceId_.empty())
            SetWindowsIdentity();
        controls::Grid::SetColumn(sourceTitle_, 1);
        header.Children().Append(sourceTitle_);
        nextSession_ = IconButton(controls::Symbol::Switch, L"Next media app");
        nextSession_.Width(switchSize);
        nextSession_.Height(switchSize);
        nextSession_.Visibility(xaml::Visibility::Collapsed);
        controls::Grid::SetColumn(nextSession_, 2);
        header.Children().Append(nextSession_);
        panel.Children().Append(header);

        constexpr double titleHeight = 20;
        constexpr double subtitleHeight = 16;
        constexpr double subtitleGap = 2;
        constexpr double timelineHeight = 32;
        constexpr double timelineTop = 3;
        constexpr double timelineBottom = 4;
        constexpr double actionHeight = 32;
        constexpr double coverGap = 12;
        constexpr double coverSize = titleHeight + subtitleGap + subtitleHeight
            + timelineTop + timelineHeight + timelineBottom + actionHeight;
        controls::Grid body;
        body.Margin(xaml::Thickness{0, 8, 0, 0});
        controls::ColumnDefinition artColumn;
        artColumn.Width(xaml::GridLength{coverSize + coverGap, xaml::GridUnitType::Pixel});
        controls::ColumnDefinition trackColumn;
        trackColumn.Width(xaml::GridLength{1, xaml::GridUnitType::Star});
        body.ColumnDefinitions().Append(artColumn);
        body.ColumnDefinitions().Append(trackColumn);
        controls::Button art;
        art.Width(coverSize);
        art.Height(coverSize);
        art.MinWidth(0);
        art.MinHeight(0);
        art.Padding(xaml::Thickness{0, 0, 0, 0});
        art.BorderThickness(xaml::Thickness{0, 0, 0, 0});
        art.CornerRadius(xaml::CornerRadius{4, 4, 4, 4});
        art.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Colors::Transparent()});
        art.HorizontalContentAlignment(xaml::HorizontalAlignment::Stretch);
        art.VerticalContentAlignment(xaml::VerticalAlignment::Stretch);
        art.HorizontalAlignment(xaml::HorizontalAlignment::Left);
        art.VerticalAlignment(xaml::VerticalAlignment::Top);
        const auto openName = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE
            ? L"打开播放应用" : L"Open media app";
        xaml::Automation::AutomationProperties::SetName(art, openName);
        const bool canOpenApp = !IsAirPlay();
        art.IsTabStop(canOpenApp);
        art.IsHitTestVisible(canOpenApp);
        controls::Grid artLayers;
        artLayers.Children().Append(CardIcon(controls::Symbol::MusicInfo, 20));
        controls::Border coverFrame;
        coverFrame.CornerRadius(xaml::CornerRadius{4, 4, 4, 4});
        cover_ = xaml::Media::ImageBrush{};
        cover_.Stretch(xaml::Media::Stretch::UniformToFill);
        coverFrame.Background(cover_);
        artLayers.Children().Append(coverFrame);
        art.Content(artLayers);
        body.Children().Append(art);

        controls::StackPanel track;
        track.VerticalAlignment(xaml::VerticalAlignment::Top);
        title_ = controls::TextBlock{};
        title_.FontSize(15);
        title_.Height(titleHeight);
        title_.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        SetCardText(title_, L"");
        artist_ = controls::TextBlock{};
        artist_.FontSize(11);
        artist_.Height(subtitleHeight);
        artist_.Margin(xaml::Thickness{0, subtitleGap, 0, 0});
        artist_.Opacity(0.75);
        artist_.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        for (auto const& line : {title_, artist_}) {
            line.IsTextTrimmedChanged([](controls::TextBlock const& block, auto const&) noexcept {
                try { UpdateTrackTooltip(block); } catch (...) {}
            });
        }
        track.Children().Append(title_);
        track.Children().Append(artist_);
        controls::Grid::SetColumn(track, 1);
        body.Children().Append(track);
        controls::Grid::SetRow(body, 1);
        panel.Children().Append(body);

        controls::Grid timeline;
        timeline.Height(timelineHeight);
        timeline.Margin(xaml::Thickness{0, timelineTop, 0, timelineBottom});
        for (auto width : {xaml::GridUnitType::Auto, xaml::GridUnitType::Star, xaml::GridUnitType::Auto}) {
            controls::ColumnDefinition column;
            column.Width(xaml::GridLength{1, width});
            timeline.ColumnDefinitions().Append(column);
        }
        const bool chinese = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE;
        rewind_ = IconButton(winrt::hstring{L"\uEB9E"}, chinese ? L"快退" : L"Rewind");
        fastForward_ = IconButton(winrt::hstring{L"\uEB9D"}, chinese ? L"快进" : L"Fast forward");
        for (auto const& button : {rewind_, fastForward_}) {
            button.Width(24);
            button.Height(24);
            button.VerticalAlignment(xaml::VerticalAlignment::Top);
            timeline.Children().Append(button);
        }
        controls::Grid::SetColumn(fastForward_, 2);

        controls::Grid progress;
        progress.Margin(xaml::Thickness{4, 0, 4, 0});
        controls::Grid::SetColumn(progress, 1);
        slider_ = controls::Slider{};
        slider_.Maximum(1);
        slider_.StepFrequency(1);
        slider_.IsThumbToolTipEnabled(false);
        slider_.MinHeight(24);
        slider_.Height(24);
        slider_.VerticalAlignment(xaml::VerticalAlignment::Top);
        xaml::Media::TranslateTransform trackAlignment;
        trackAlignment.Y(-4);
        slider_.RenderTransform(trackAlignment);
        xaml::Automation::AutomationProperties::SetName(slider_, L"Playback position");
        progress.Children().Append(slider_);

        controls::Grid times;
        times.Margin(xaml::Thickness{2, 18, 2, 0});
        times.VerticalAlignment(xaml::VerticalAlignment::Top);
        times.IsHitTestVisible(false);
        for (int edge = 0; edge < 2; ++edge) {
            controls::ColumnDefinition column;
            column.Width(xaml::GridLength{1, xaml::GridUnitType::Star});
            times.ColumnDefinitions().Append(column);
        }
        elapsedTime_ = controls::TextBlock{};
        durationTime_ = controls::TextBlock{};
        durationTime_.TextAlignment(xaml::TextAlignment::Right);
        controls::Grid::SetColumn(durationTime_, 1);
        for (auto const& text : {elapsedTime_, durationTime_}) {
            text.FontSize(11);
            text.FontFamily(xaml::Media::FontFamily{L"Segoe UI Variable Text"});
            text.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
            text.Text(L"—");
            times.Children().Append(text);
        }
        progress.Children().Append(times);
        timeline.Children().Append(progress);
        track.Children().Append(timeline);

        controls::Grid actions;
        actions.Height(actionHeight);
        // Column 3 stays empty until a future action occupies the reserved slot.
        for (int index = 0; index < 5; ++index) {
            controls::ColumnDefinition column;
            column.Width(xaml::GridLength{1, xaml::GridUnitType::Star});
            actions.ColumnDefinitions().Append(column);
        }
        previous_ = IconButton(controls::Symbol::Previous, L"Previous track", true);
        play_ = IconButton(controls::Symbol::Play, L"Play or pause", true);
        playIcon_ = play_.Content().as<controls::FontIcon>();
        next_ = IconButton(controls::Symbol::Next, L"Next track", true);
        controls::Grid::SetColumn(play_, 1);
        controls::Grid::SetColumn(next_, 2);
        for (auto const& button : {previous_, play_, next_}) {
            button.ClearValue(xaml::FrameworkElement::WidthProperty());
            button.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
            button.Height(actionHeight);
            button.Margin(xaml::Thickness{0, 0, 4, 0});
            actions.Children().Append(button);
        }

        relay_ = controls::Primitives::ToggleButton{};
        const auto relayName = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE
            ? L"禁用回控" : L"Block playback controls";
        relay_.Content(CardIcon(L"\uE733", 16));
        relay_.Padding(xaml::Thickness{0, 0, 0, 0});
        relay_.MinWidth(0);
        relay_.MinHeight(0);
        relay_.Height(actionHeight);
        relay_.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
        relay_.VerticalAlignment(xaml::VerticalAlignment::Center);
        xaml::Automation::AutomationProperties::SetName(relay_, relayName);
        controls::ToolTipService::SetToolTip(relay_, winrt::box_value(relayName));
        controls::Grid::SetColumn(relay_, 4);
        if (!RelayName()) relay_.Visibility(xaml::Visibility::Collapsed);
        actions.Children().Append(relay_);
        track.Children().Append(actions);

        auto weak = weak_from_this();
        rewind_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock()) self->Scan(false); }
            catch (...) {}
        });
        fastForward_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock()) self->Scan(true); }
            catch (...) {}
        });
        art.Click([weak](auto const&, auto const&) noexcept {
            try {
                if (auto self = weak.lock(); self && self->OwnsCard() && self->session_) self->OpenMediaApp();
            } catch (...) {}
        });
        slider_.ValueChanged([weak](auto const&, auto const& args) noexcept {
            try {
                if (auto self = weak.lock(); self && !self->updating_ && self->OwnsCard()) {
                    self->pendingSeek_ = args.NewValue();
                    self->seekAt_ = std::chrono::steady_clock::now() + 180ms;
                }
            } catch (...) {}
        });
        relay_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock(); self && !self->updating_) self->ToggleRelay(); }
            catch (...) {}
        });
        previous_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock(); self && self->OwnsCard()) {
                if (self->session_) self->session_.TrySkipPreviousAsync();
                else self->InvokeSystem(Action::Previous);
            } }
            catch (...) {}
        });
        play_.Click([weak](auto const&, auto const&) noexcept {
            try {
                if (auto self = weak.lock(); self && self->OwnsCard()) {
                    if (!self->session_) return self->InvokeSystem(Action::Play);
                    auto playback = self->session_.GetPlaybackInfo();
                    auto capabilities = playback ? playback.Controls() : nullptr;
                    if (!capabilities) return;
                    auto playing = playback.PlaybackStatus() == media::GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing;
                    if (playing && capabilities.IsPauseEnabled()) self->session_.TryPauseAsync();
                    else if (!playing && capabilities.IsPlayEnabled()) self->session_.TryPlayAsync();
                    else if (capabilities.IsPlayPauseToggleEnabled()) self->session_.TryTogglePlayPauseAsync();
                }
            } catch (...) {}
        });
        next_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock(); self && self->OwnsCard()) {
                if (self->session_) self->session_.TrySkipNextAsync();
                else self->InvokeSystem(Action::Next);
            } }
            catch (...) {}
        });
        nextSession_.Click([weak](auto const&, auto const&) noexcept {
            try {
                if (auto self = weak.lock(); self && self->OwnsCard()) {
                    if (auto command = self->NextSessionCommand(); command && command.CanExecute(nullptr)) {
                        command.Execute(nullptr);
                        self->QueueRefresh();
                    }
                }
            } catch (...) {}
        });

        controls::Grid::SetRow(panel, controls::Grid::GetRow(root));
        controls::Grid::SetRowSpan(panel, controls::Grid::GetRowSpan(root));
        controls::Grid::SetColumn(panel, controls::Grid::GetColumn(root));
        controls::Grid::SetColumnSpan(panel, controls::Grid::GetColumnSpan(root));
        region.Children().Append(panel);
        panelHost_ = winrt::make_weak(region);
        panel_ = panel;
        if (!layoutMounted_) {
            SetLayout(root, xaml::UIElement::VisibilityProperty(), winrt::box_value(xaml::Visibility::Collapsed));
            SizeToContent(region);
            if (auto host = sourceHost_.get()) SizeToContent(host);
            layoutMounted_ = true;
        }
        return true;
    }

    xaml::Input::ICommand NextSessionCommand()
    {
        foundation::IInspectable command{nullptr};
        if (model_ && SUCCEEDED(model_->get_SwitchCurrentSessionToNextCommand(
                reinterpret_cast<::IInspectable**>(winrt::put_abi(command)))))
            return command.try_as<xaml::Input::ICommand>();
        return nullptr;
    }


    void Scan(bool forward)
    {
        if (!OwnsCard() || !session_) return;
        auto playback = session_.GetPlaybackInfo();
        auto capabilities = playback ? playback.Controls() : nullptr;
        if (!capabilities) return;
        if (forward && capabilities.IsFastForwardEnabled()) session_.TryFastForwardAsync();
        else if (!forward && capabilities.IsRewindEnabled()) session_.TryRewindAsync();
        else if (!IsAirPlay() && capabilities.IsPlaybackPositionEnabled()) {
            auto timeline = session_.GetTimelineProperties();
            if (!timeline) return;
            auto min = timeline.MinSeekTime(), max = timeline.MaxSeekTime();
            if (max <= min) return;
            auto delta = std::chrono::duration_cast<foundation::TimeSpan>(forward ? 10s : -10s);
            session_.TryChangePlaybackPositionAsync(std::clamp(shownPosition_ + delta, min, max).count());
        }
    }

    void ToggleRelay()
    {
        const auto name = RelayName();
        if (!name || !OwnsCard()) return;
        winrt::handle state(OpenEventW(EVENT_MODIFY_STATE, FALSE, name));
        if (!state) return;
        auto checked = relay_.IsChecked();
        if (checked && checked.Value()) ResetEvent(state.get());
        else SetEvent(state.get());
    }

    static winrt::fire_and_forget ReadMetadata(std::weak_ptr<Card> weak, controls::Grid panel,
        media::GlobalSystemMediaTransportControlsSession session)
    {
        try {
            auto properties = co_await session.TryGetMediaPropertiesAsync();
            auto self = weak.lock();
            if (self && self->panel_ == panel && self->OwnsCard() && properties) {
                SetTrackText(self->title_, properties.Title());
                std::wstring subtitle(properties.Artist());
                if (!properties.AlbumTitle().empty()) {
                    if (!subtitle.empty()) subtitle += L" \u00b7 ";
                    subtitle += properties.AlbumTitle();
                }
                SetTrackText(self->artist_, subtitle);
                std::wstring key(properties.Title());
                key.push_back(L'\0');
                key += properties.Artist();
                key.push_back(L'\0');
                key += properties.AlbumTitle();
                if (self->artworkKey_ != key) {
                    self->artworkKey_.clear();
                    self->cover_.ImageSource(nullptr);
                    auto thumbnail = properties.Thumbnail();
                    self.reset();
                    if (thumbnail) {
                        auto stream = co_await thumbnail.OpenReadAsync();
                        xaml::Media::Imaging::BitmapImage image;
                        image.DecodePixelWidth(192);
                        co_await image.SetSourceAsync(stream);
                        if (auto owner = weak.lock(); owner && owner->panel_ == panel && owner->OwnsCard()) {
                            owner->cover_.ImageSource(image);
                            owner->artworkKey_ = std::move(key);
                        }
                    }
                }
            }
        } catch (...) {}
        if (auto self = weak.lock()) self->readingMetadata_ = false;
    }

    static winrt::fire_and_forget LoadAppLogo(xaml::Media::Imaging::BitmapImage bitmap, std::vector<uint8_t> png)
    {
        try {
            winrt::Windows::Storage::Streams::InMemoryRandomAccessStream stream;
            winrt::Windows::Storage::Streams::DataWriter writer(stream);
            writer.WriteBytes(png);
            co_await writer.StoreAsync();
            writer.DetachStream();
            stream.Seek(0);
            co_await bitmap.SetSourceAsync(stream);
        } catch (...) {}
    }

    static winrt::fire_and_forget LoadWindowsLogo(winrt::hstring appId, controls::Image image, controls::FontIcon fallback)
    {
        namespace imaging = winrt::Windows::Graphics::Imaging;
        try {
            winrt::apartment_context ui;
            co_await winrt::resume_background();
            auto icon = CropIcon(ReadShellIcon(appId));
            if (icon.bgra.empty()) {
                auto app = winrt::Windows::ApplicationModel::AppInfo::GetFromAppUserModelId(appId);
                if (!app) co_return;
                auto reference = app.DisplayInfo().GetLogo({48, 48});
                if (!reference) co_return;
                auto stream = co_await reference.OpenReadAsync();
                auto decoder = co_await imaging::BitmapDecoder::CreateAsync(stream);
                if (decoder.PixelWidth() > 512 || decoder.PixelHeight() > 512) co_return;
                auto decoded = co_await decoder.GetPixelDataAsync(imaging::BitmapPixelFormat::Bgra8,
                    imaging::BitmapAlphaMode::Premultiplied, imaging::BitmapTransform{},
                    imaging::ExifOrientationMode::IgnoreExifOrientation, imaging::ColorManagementMode::DoNotColorManage);
                auto pixels = decoded.DetachPixelData();
                icon = CropIcon({static_cast<int>(decoder.PixelWidth()), static_cast<int>(decoder.PixelHeight()),
                    {pixels.begin(), pixels.end()}});
            }
            if (icon.bgra.empty()) co_return;
            co_await ui;
            xaml::Media::Imaging::WriteableBitmap bitmap(icon.width, icon.height);
            auto buffer = bitmap.PixelBuffer().as<::Windows::Storage::Streams::IBufferByteAccess>();
            BYTE* data{};
            winrt::check_hresult(buffer->Buffer(&data));
            std::memcpy(data, icon.bgra.data(), icon.bgra.size());
            bitmap.Invalidate();
            image.Source(bitmap);
            fallback.Visibility(xaml::Visibility::Collapsed);
        } catch (...) {}
    }

    void SetWindowsIdentity()
    {
        std::wstring name(sourceId_);
        if (auto slash = name.find_last_of(L"\\/"); slash != std::wstring::npos) name.erase(0, slash + 1);
        if (name.size() > 4 && _wcsicmp(name.c_str() + name.size() - 4, L".exe") == 0) name.resize(name.size() - 4);
        windowsApp_ = FindWindowsApp(sourceId_);
        if (windowsApp_) {
            PWSTR displayName{};
            if (SUCCEEDED(windowsApp_->GetDisplayName(SIGDN_NORMALDISPLAY, &displayName))) {
                std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> owned(displayName, CoTaskMemFree);
                if (owned && *owned) name = owned.get();
            }
        }
        if (!windowsApp_) {
            try {
                auto app = winrt::Windows::ApplicationModel::AppInfo::GetFromAppUserModelId(sourceId_);
                if (app) {
                    auto displayName = app.DisplayInfo().DisplayName();
                    if (!displayName.empty()) name = displayName;
                }
            } catch (...) {}
        }
        SetCardText(sourceTitle_, name);
        LoadWindowsLogo(sourceId_, appLogo_, logoFallback_);
    }

    void OpenMediaApp()
    {
        if (IsAndroid(sourceId_)) {
            const auto identity = ReadCardIdentity(sourceId_);
            if (ActivateExistingWindow(ExistingAppWindow(identity.packageId, false))) return;
            winrt::handle activate(OpenEventW(EVENT_MODIFY_STATE, FALSE, OpenActivity));
            if (activate) SetEvent(activate.get());
            return;
        }
        if (IsAirPlay() || ActivateExistingWindow(SessionWindow(sourceId_)) ||
            ActivateExistingWindow(ExistingAppWindow(sourceId_, true)) || !windowsApp_) return;
        PIDLIST_ABSOLUTE item{};
        if (FAILED(SHGetIDListFromObject(windowsApp_.get(), &item))) return;
        SHELLEXECUTEINFOW launch{sizeof(launch)};
        launch.fMask = SEE_MASK_IDLIST | SEE_MASK_FLAG_NO_UI;
        launch.lpIDList = item;
        launch.nShow = SW_SHOWNORMAL;
        ShellExecuteExW(&launch);
        ILFree(item);
    }

    void UpdateIdentity()
    {
        auto identity = ReadCardIdentity(sourceId_);
        if (identity.title.empty()) return;
        if (sourceTitle_.Text() != identity.title) SetCardText(sourceTitle_, identity.title);
        if (appIcon_ == identity.icon) return;
        appIcon_ = std::move(identity.icon);
        appLogo_.Source(nullptr);
        logoFallback_.Visibility(appIcon_.empty() ? xaml::Visibility::Visible : xaml::Visibility::Collapsed);
        if (!appIcon_.empty()) {
            xaml::Media::Imaging::BitmapImage bitmap;
            appLogo_.Source(bitmap);
            LoadAppLogo(bitmap, appIcon_);
        }
    }

    enum class Action { Previous, Play, Next };
    using NativeButton = controls::Primitives::ButtonBase;

    struct NativeCard {
        std::map<Action, NativeButton> buttons;
        winrt::hstring title, artist, app;
        std::vector<winrt::hstring> lines;
        xaml::Media::ImageSource artwork{nullptr};
        bool playing{};

        void Read(xaml::DependencyObject const& node, unsigned depth = 0)
        {
            if (!node || depth > 16) return;
            auto element = node.try_as<xaml::FrameworkElement>();
            if (depth && element && element.Visibility() == xaml::Visibility::Collapsed) return;
            std::wstring name = element ? std::wstring(element.Name()) : std::wstring{};
            CharLowerBuffW(name.data(), static_cast<DWORD>(name.size()));
            auto has = [&](PCWSTR part) { return name.find(part) != std::wstring::npos; };
            if (auto button = node.try_as<NativeButton>()) {
                if (has(L"session") || has(L"switch")) return;
                if (has(L"previous") || has(L"prevtrack")) buttons.insert_or_assign(Action::Previous, button);
                else if (has(L"next")) buttons.insert_or_assign(Action::Next, button);
                else if (has(L"play") || has(L"pause")) {
                    buttons.insert_or_assign(Action::Play, button);
                    playing = has(L"pause") && !has(L"play");
                    if (auto icon = button.Content().try_as<controls::FontIcon>())
                        playing = icon.Glyph() == IconGlyph(controls::Symbol::Pause);
                    if (auto icon = button.Content().try_as<controls::SymbolIcon>())
                        playing = icon.Symbol() == controls::Symbol::Pause;
                }
                return;
            }
            if (auto block = node.try_as<controls::TextBlock>()) {
                auto text = block.Text();
                if (text.empty()) return;
                if (has(L"source") || has(L"appname")) app = text;
                else if (has(L"artist") || has(L"subtitle") || has(L"secondary")) artist = text;
                else if (has(L"title") || has(L"primary")) title = text;
                else lines.push_back(text);
                return;
            }
            if (auto image = node.try_as<controls::Image>(); image && !has(L"logo") && !has(L"icon"))
                artwork = image.Source();
            using Tree = xaml::Media::VisualTreeHelper;
            const auto count = Tree::GetChildrenCount(node);
            for (int i = 0; i < count; ++i) Read(Tree::GetChild(node, i), depth + 1);
        }

        xaml::Input::ICommand Command(Action action) const
        {
            auto it = buttons.find(action);
            if (it == buttons.end() || !it->second.IsEnabled()) return nullptr;
            auto command = it->second.Command();
            return command && command.CanExecute(it->second.CommandParameter()) ? command : nullptr;
        }
    };

    void InvokeSystem(Action action)
    {
        NativeCard card;
        card.Read(root_.get());
        if (auto command = card.Command(action))
            command.Execute(card.buttons.at(action).CommandParameter());
    }

    void UpdateFromSystem(controls::Grid const& root, bool canControl)
    {
        NativeCard card;
        card.Read(root);
        for (auto const& line : card.lines) {
            if (card.title.empty()) card.title = line;
            else if (card.artist.empty()) card.artist = line;
        }
        SetTrackText(title_, card.title);
        SetTrackText(artist_, card.artist);
        if (sourceId_.empty() && sourceTitle_.Text() != card.app) SetCardText(sourceTitle_, card.app);
        if (cover_.ImageSource() != card.artwork) cover_.ImageSource(card.artwork);
        SetButtonEnabled(previous_, canControl && card.Command(Action::Previous));
        SetButtonEnabled(play_, canControl && card.Command(Action::Play));
        SetButtonEnabled(next_, canControl && card.Command(Action::Next));
        playIcon_.Glyph(IconGlyph(card.playing ? controls::Symbol::Pause : controls::Symbol::Play));
    }

    void UpdateControls(controls::Grid const& root)
    {
        const auto relayName = RelayName();
        winrt::handle state(relayName ? OpenEventW(SYNCHRONIZE, FALSE, relayName) : nullptr);
        bool canControl = !relayName || (state && WaitForSingleObject(state.get(), 0) == WAIT_OBJECT_0);
        auto timeline = session_ ? session_.GetTimelineProperties() : nullptr;
        auto playback = session_ ? session_.GetPlaybackInfo() : nullptr;
        auto capabilities = playback ? playback.Controls() : nullptr;
        playing_ = playback && playback.PlaybackStatus() == media::GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing;
        if (session_) {
            SetButtonEnabled(previous_, canControl && capabilities && capabilities.IsPreviousEnabled());
            SetButtonEnabled(next_, canControl && capabilities && capabilities.IsNextEnabled());
            SetButtonEnabled(play_, canControl && capabilities &&
                (capabilities.IsPlayPauseToggleEnabled() || (playing_ ? capabilities.IsPauseEnabled() : capabilities.IsPlayEnabled())));
            playIcon_.Glyph(IconGlyph(playing_ ? controls::Symbol::Pause : controls::Symbol::Play));
        } else {
            UpdateFromSystem(root, canControl);
        }
        bool canSwitchSessions{};
        if (model_) model_->get_CanSwitchSessions(&canSwitchSessions);
        nextSession_.Visibility(canSwitchSessions ? xaml::Visibility::Visible : xaml::Visibility::Collapsed);
        auto switchCommand = NextSessionCommand();
        SetButtonEnabled(nextSession_, canSwitchSessions && switchCommand && switchCommand.CanExecute(nullptr));
        auto now = std::chrono::steady_clock::now();
        if (session_ && !readingMetadata_ && now >= metadataAt_) {
            readingMetadata_ = true;
            metadataAt_ = now + 1500ms;
            if (relayName) UpdateIdentity();
            ReadMetadata(weak_from_this(), panel_, session_);
        }
        auto start = timeline ? timeline.StartTime() : foundation::TimeSpan{};
        auto end = timeline ? timeline.EndTime() : start;
        auto position = timeline ? timeline.Position() : start;
        if (timeline && playing_) {
            auto rate = playback.PlaybackRate();
            auto elapsed = winrt::clock::now() - timeline.LastUpdatedTime();
            if (elapsed.count() > 0) {
                double speed = rate ? rate.Value() : 1.0;
                position += foundation::TimeSpan(static_cast<int64_t>(elapsed.count() * speed));
            }
        }
        double length = std::chrono::duration<double>(end - start).count();
        double elapsed = std::clamp(std::chrono::duration<double>(position - start).count(), 0.0, std::max(0.0, length));
        bool canSeek = canControl && timeline && capabilities && capabilities.IsPlaybackPositionEnabled()
            && timeline.MaxSeekTime() > timeline.MinSeekTime() && length > 0 && !IsAirPlay();
        shownPosition_ = start + std::chrono::duration_cast<foundation::TimeSpan>(std::chrono::duration<double>(elapsed));
        SetButtonEnabled(rewind_, canControl && capabilities && (capabilities.IsRewindEnabled() || canSeek));
        SetButtonEnabled(fastForward_, canControl && capabilities && (capabilities.IsFastForwardEnabled() || canSeek));
        updating_ = true;
        try {
            SetButtonEnabled(relay_, static_cast<bool>(state));
            relay_.IsChecked(state && !canControl);
            slider_.IsEnabled(canSeek);
            slider_.Maximum(std::max(1.0, length));
            if (!canSeek) pendingSeek_.reset();
            if (pendingSeek_) {
                elapsed = std::clamp(*pendingSeek_, 0.0, length);
                if (std::chrono::steady_clock::now() >= seekAt_ && OwnsCard()) {
                    auto target = start + std::chrono::duration_cast<foundation::TimeSpan>(
                        std::chrono::duration<double>(elapsed));
                    target = std::clamp(target, timeline.MinSeekTime(), timeline.MaxSeekTime());
                    pendingSeek_.reset();
                    session_.TryChangePlaybackPositionAsync(target.count());
                }
            } else {
                slider_.Value(elapsed);
            }
            elapsedTime_.Text(length > 0 ? FormatTime(elapsed) : L"—");
            durationTime_.Text(length > 0 ? FormatTime(length) : L"—");
        } catch (...) {
            updating_ = false;
            throw;
        }
        updating_ = false;
    }

    winrt::weak_ref<controls::Grid> root_;
    xaml::DispatcherTimer timer_;
    foundation::IInspectable source_{nullptr};
    winrt::com_ptr<CardViewModel> model_;
    markup::IXamlMember viewModelMember_{nullptr};
    winrt::weak_ref<xaml::FrameworkElement> sourceHost_;
    winrt::event_token identityChanged_;
    winrt::weak_ref<controls::Grid> panelHost_;
    controls::Grid panel_{nullptr};
    std::vector<LayoutValue> layoutValues_;
    controls::Slider slider_{nullptr};
    controls::TextBlock elapsedTime_{nullptr}, durationTime_{nullptr};
    controls::Button rewind_{nullptr}, fastForward_{nullptr};
    controls::Primitives::ToggleButton relay_{nullptr};
    xaml::Media::ImageBrush cover_{nullptr};
    controls::Image appLogo_{nullptr};
    controls::FontIcon logoFallback_{nullptr};
    winrt::com_ptr<IShellItem> windowsApp_;
    controls::TextBlock sourceTitle_{nullptr};
    controls::TextBlock title_{nullptr};
    controls::TextBlock artist_{nullptr};
    controls::Button previous_{nullptr};
    controls::Button play_{nullptr};
    controls::Button next_{nullptr};
    controls::Button nextSession_{nullptr};
    controls::FontIcon playIcon_{nullptr};
    winrt::handle mounted_;
    media::GlobalSystemMediaTransportControlsSessionManager manager_{nullptr};
    media::GlobalSystemMediaTransportControlsSession session_{nullptr};
    foundation::IInspectable selectedItem_{nullptr};
    winrt::hstring sourceId_;
    std::optional<double> pendingSeek_;
    foundation::TimeSpan shownPosition_{};
    std::chrono::steady_clock::time_point seekAt_;
    std::chrono::steady_clock::time_point managerRetryAt_;
    std::chrono::steady_clock::time_point metadataAt_;
    std::wstring artworkKey_;
    std::vector<uint8_t> appIcon_;
    bool requestingManager_{};
    bool refreshing_{};
    bool refreshQueued_{};
    bool selectionChanged_{};
    bool layoutMounted_{};
    bool updating_{};
    bool readingMetadata_{};
    bool playing_{};
};

thread_local std::map<::IUnknown*, std::shared_ptr<Card>> mediaCards;

void ObserveMediaRoot(::IInspectable* element)
{
    winrt::com_ptr<::IInspectable> object;
    object.copy_from(element);
    auto root = object.try_as<controls::Grid>();
    if (!root || root.Name() != L"MediaTransportControlsRoot") return;
    auto identity = object.as<::IUnknown>();
    if (mediaCards.find(identity.get()) != mediaCards.end()) return;

    auto card = std::make_shared<Card>(root);
    auto unloaded = std::make_shared<winrt::event_token>();
    *unloaded = root.Unloaded([key = identity.get(), unloaded](auto const& sender, auto const&) noexcept {
        try {
            sender.template as<controls::Grid>().Unloaded(*unloaded);
            auto found = mediaCards.find(key);
            if (found == mediaCards.end()) return;
            auto card = std::move(found->second);
            mediaCards.erase(found);
            card->Stop();
        } catch (...) {}
    });
    try {
        mediaCards.emplace(identity.get(), card);
        card->Start();
    } catch (...) {
        mediaCards.erase(identity.get());
        root.Unloaded(*unloaded);
        throw;
    }
}

struct Watcher : winrt::implements<Watcher, IVisualTreeServiceCallback2, winrt::non_agile>
{
    explicit Watcher(winrt::com_ptr<IXamlDiagnostics> site) : diagnostics(std::move(site)) {}

    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(ParentChildRelation, VisualElement element,
        VisualMutationType kind) noexcept override
    {
        try {
            if (kind != Add || !element.Name) return S_OK;
            const std::wstring_view name(element.Name);
            if (name != L"MediaTransportControlsRoot" && name != L"Footer" && name != L"VolumeL2Button") return S_OK;
            winrt::com_ptr<::IInspectable> abi;
            if (FAILED(diagnostics->GetIInspectableFromHandle(element.Handle, abi.put()))) return S_OK;
            if (name == L"MediaTransportControlsRoot") ObserveMediaRoot(abi.get());
            else if (auto mixer = GetModuleHandleW(L"vmex_tap.dll")) {
                using ObserveMixer = void (WINAPI*)(::IInspectable*);
                auto observe = reinterpret_cast<ObserveMixer>(GetProcAddress(mixer, "VmExtTapObserveQuickSettingsElement"));
                if (observe) observe(abi.get());
            }
        } catch (...) {}
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnElementStateChanged(InstanceHandle, VisualElementState, LPCWSTR) noexcept override
    {
        return S_OK;
    }

    winrt::com_ptr<IXamlDiagnostics> diagnostics;
    winrt::handle attachment;
};

struct Site : winrt::implements<Site, IObjectWithSite>
{
    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* value) noexcept override
    {
        try {
            site.copy_from(value);
            if (!site) return S_OK;
            auto attachment = winrt::handle(CreateEventW(
                nullptr, TRUE, FALSE, AttachmentName(GetCurrentProcessId()).c_str()));
            if (!attachment) return HRESULT_FROM_WIN32(GetLastError());
            if (GetLastError() == ERROR_ALREADY_EXISTS) return S_OK;
            auto watcher = winrt::make_self<Watcher>(site.as<IXamlDiagnostics>());
            watcher->attachment = std::move(attachment);
            auto raw = watcher.detach();
            // Advising from the site callback can deadlock while XAML initializes.
            HANDLE worker = CreateThread(nullptr, 0, [](void* context) -> DWORD {
                winrt::com_ptr<Watcher> self;
                self.attach(static_cast<Watcher*>(context));
                try {
                    winrt::init_apartment();
                    if (SUCCEEDED(self->diagnostics.as<IVisualTreeService3>()->AdviseVisualTreeChange(self.get())))
                        SetEvent(self->attachment.get());
                } catch (...) {}
                return 0;
            }, raw, 0, nullptr);
            if (worker) {
                CloseHandle(worker);
                return S_OK;
            }
            auto error = GetLastError();
            raw->Release();
            return HRESULT_FROM_WIN32(error);
        } catch (...) { return winrt::to_hresult(); }
    }

    HRESULT STDMETHODCALLTYPE GetSite(REFIID id, void** value) noexcept override { return site.as(id, value); }
    winrt::com_ptr<IUnknown> site;
};

struct Factory : winrt::implements<Factory, IClassFactory>
{
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID id, void** value) noexcept override
    {
        if (outer) return CLASS_E_NOAGGREGATION;
        try { return winrt::make_self<Site>().as(id, value); }
        catch (...) { return winrt::to_hresult(); }
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override { return S_OK; }
};

std::vector<unsigned char> TokenInfo(HANDLE token, TOKEN_INFORMATION_CLASS kind)
{
    DWORD required{};
    GetTokenInformation(token, kind, nullptr, 0, &required);
    std::vector<unsigned char> data(required);
    if (!required || !GetTokenInformation(token, kind, data.data(), required, &required)) data.clear();
    return data;
}

bool SameUserAndIntegrity(HANDLE process)
{
    HANDLE selfToken{}, hostToken{};
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &selfToken)) return false;
    winrt::handle self(selfToken);
    if (!OpenProcessToken(process, TOKEN_QUERY, &hostToken)) return false;
    winrt::handle host(hostToken);
    auto selfUser = TokenInfo(self.get(), TokenUser);
    auto hostUser = TokenInfo(host.get(), TokenUser);
    auto selfIntegrity = TokenInfo(self.get(), TokenIntegrityLevel);
    auto hostIntegrity = TokenInfo(host.get(), TokenIntegrityLevel);
    return !selfUser.empty() && !hostUser.empty() && !selfIntegrity.empty() && !hostIntegrity.empty()
        && EqualSid(reinterpret_cast<TOKEN_USER*>(selfUser.data())->User.Sid,
            reinterpret_cast<TOKEN_USER*>(hostUser.data())->User.Sid)
        && EqualSid(reinterpret_cast<TOKEN_MANDATORY_LABEL*>(selfIntegrity.data())->Label.Sid,
            reinterpret_cast<TOKEN_MANDATORY_LABEL*>(hostIntegrity.data())->Label.Sid);
}

bool HasControlCenter(DWORD pid)
{
    winrt::handle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, pid));
    MODULEENTRY32W entry{sizeof(entry)};
    if (!Module32FirstW(snapshot.get(), &entry)) return false;
    do {
        if (!_wcsicmp(entry.szModule, L"ControlCenter.dll")) return true;
    } while (Module32NextW(snapshot.get(), &entry));
    return false;
}

DWORD FindQuickSettingsHost()
{
    DWORD session{};
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &session) || session == 0) return 0;
    wchar_t windows[MAX_PATH];
    if (!GetWindowsDirectoryW(windows, ARRAYSIZE(windows))) return 0;
    const std::wstring systemHost = std::wstring(windows) + L"\\System32\\ShellHost.exe";
    const std::wstring legacyHost = std::wstring(windows) +
        L"\\SystemApps\\ShellExperienceHost_cw5n1h2txyewy\\ShellExperienceHost.exe";
    winrt::handle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
    PROCESSENTRY32W entry{sizeof(entry)};
    if (!Process32FirstW(snapshot.get(), &entry)) return 0;
    do {
        if (_wcsicmp(entry.szExeFile, L"ShellHost.exe") && _wcsicmp(entry.szExeFile, L"ShellExperienceHost.exe")) continue;
        DWORD hostSession{};
        if (!ProcessIdToSessionId(entry.th32ProcessID, &hostSession) || hostSession != session) continue;
        winrt::handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, entry.th32ProcessID));
        wchar_t actual[MAX_PATH];
        DWORD length = ARRAYSIZE(actual);
        if (process && QueryFullProcessImageNameW(process.get(), 0, actual, &length)
            && (!_wcsicmp(actual, systemHost.c_str()) || !_wcsicmp(actual, legacyHost.c_str()))
            && SameUserAndIntegrity(process.get()) && HasControlCenter(entry.th32ProcessID))
            return entry.th32ProcessID;
    } while (Process32NextW(snapshot.get(), &entry));
    return 0;
}

} // namespace

extern "C" __declspec(dllexport) BOOL WINAPI ActivateRegisteredWindow(PCWSTR appId) noexcept
{
    return appId && ActivateExistingWindow(ExistingAppWindow(appId, false));
}

#pragma comment(linker, "/EXPORT:DllGetClassObject,PRIVATE")
extern "C" __declspec(dllexport) void WINAPI WsaSmtcBridgeObserveQuickSettingsElement(::IInspectable* element) noexcept
{
    try { if (element) ObserveMediaRoot(element); } catch (...) {}
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID id, void** value)
{
    if (clsid != SiteId) return CLASS_E_CLASSNOTAVAILABLE;
    try { return winrt::make_self<Factory>().as(id, value); }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" __declspec(dllexport) HRESULT WINAPI AttachQuickSettings() noexcept
{
    try {
        auto pid = FindQuickSettingsHost();
        if (!pid) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        winrt::handle alreadyAttached(OpenEventW(SYNCHRONIZE, FALSE, AttachmentName(pid).c_str()));
        if (alreadyAttached) return S_OK;
        static auto runtime = LoadLibraryExW(L"Windows.UI.Xaml.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!runtime) return HRESULT_FROM_WIN32(GetLastError());
        auto attach = reinterpret_cast<decltype(&InitializeXamlDiagnosticsEx)>(
            GetProcAddress(runtime, "InitializeXamlDiagnosticsEx"));
        if (!attach) return HRESULT_FROM_WIN32(GetLastError());
        wchar_t path[MAX_PATH];
        auto length = GetModuleFileNameW(module, path, ARRAYSIZE(path));
        if (!length || length >= ARRAYSIZE(path)) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
        HRESULT result = HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        for (unsigned index = 1; index <= 32; ++index) {
            auto endpoint = L"VisualDiagConnection" + std::to_wstring(index);
            result = attach(endpoint.c_str(), pid, L"", path, SiteId, nullptr);
            if (result != HRESULT_FROM_WIN32(ERROR_NOT_FOUND)) break;
        }
        return result;
    } catch (...) { return winrt::to_hresult(); }
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) module = instance;
    return TRUE;
}
