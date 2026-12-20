// SPDX-License-Identifier: GPL-3.0-only
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <activation.h>
#include <ocidl.h>
#include <tlhelp32.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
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
#include <vector>

// Windows XAML diagnostics setup follows the documented API and UWPSpy (GPL-3.0).
// The use of MediaTransportControlsRoot is based on Quick Settings Media Progress Bar
// by Peter2oo1 (GPL-3.0). The ownership binding and controls below are bridge-specific.

namespace xaml = winrt::Windows::UI::Xaml;
namespace controls = xaml::Controls;
namespace media = winrt::Windows::Media::Control;
namespace foundation = winrt::Windows::Foundation;
namespace markup = xaml::Markup;
using namespace std::chrono_literals;

namespace {

constexpr wchar_t AppId[] = L"SmtcEnhanced";
constexpr wchar_t AirPlayAppId[] = L"SmtcEnhanced.AirPlay";
constexpr wchar_t AndroidRelay[] = L"Local\\SmtcEnhanced.Control.Android.8";
constexpr wchar_t AirPlayRelay[] = L"Local\\SmtcEnhanced.Control.AirPlay.8";
constexpr wchar_t OpenActivity[] = L"Local\\SmtcEnhanced.OpenActivity";
constexpr size_t IdentityFieldLength = 256;
constexpr size_t IdentityIconCapacity = 8192;
constexpr CLSID SiteId{0x79e86393, 0x1b8d, 0x4452, {0xa1, 0xda, 0x01, 0x6e, 0x76, 0xf2, 0x97, 0x3c}};
HMODULE module;

std::wstring AttachmentName(DWORD processId)
{
    return L"Local\\SmtcEnhanced.QuickSettings.8." + std::to_wstring(processId);
}

bool IsBridge(std::wstring_view appId)
{
    return appId == AppId || appId == AirPlayAppId;
}

struct IdentitySnapshot {
    std::wstring title;
    std::vector<uint8_t> icon;
};

IdentitySnapshot ReadCardIdentity(winrt::hstring const& appId)
{
    const std::wstring name = L"Local\\" + std::wstring(appId) + L".CardIdentity.2";
    winrt::handle mapping(OpenFileMappingW(FILE_MAP_READ, FALSE, name.c_str()));
    winrt::handle gate(OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, (name + L".Lock").c_str()));
    if (!mapping || !gate) return {};
    std::array<wchar_t, 2 * IdentityFieldLength> fields{};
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
    fields.back() = L'\0';
    std::wstring title(fields.data());
    if (!title.empty() && fields[IdentityFieldLength]) {
        title += L" \u00b7 ";
        title += fields.data() + IdentityFieldLength;
    }
    return {std::move(title), {icon.begin(), icon.begin() + iconSize}};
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
            try {
                if (auto self = weak.lock()) self->Tick();
            } catch (...) {}
        });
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

    void RemoveControls()
    {
        if (auto region = panelHost_.get(); region && panel_) {
            unsigned index{};
            if (region.Children().IndexOf(panel_, index)) region.Children().RemoveAt(index);
        }
        for (auto it = layoutValues_.rbegin(); it != layoutValues_.rend(); ++it) {
            try {
                if (it->binding) it->element.SetBinding(it->property, it->binding);
                else if (it->local == xaml::DependencyProperty::UnsetValue()) it->element.ClearValue(it->property);
                else it->element.SetValue(it->property, it->local);
            } catch (winrt::hresult_error const&) {}
        }
        layoutValues_.clear();
        panelHost_ = {};
        panel_ = nullptr;
        artworkKey_.clear();
        appIcon_.clear();
        metadataAt_ = {};
        slider_ = nullptr;
        elapsedTime_ = durationTime_ = nullptr;
        relay_ = nullptr;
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
                        if (auto self = weak.lock(); self && self->panel_ && !self->OwnsCard()) self->RemoveControls();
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

    bool OwnsCard() { return !sourceId_.empty() && SelectedSource() == sourceId_; }

    bool IsAirPlay() const { return sourceId_ == AirPlayAppId; }

    wchar_t const* RelayName() const { return IsAirPlay() ? AirPlayRelay : AndroidRelay; }

    void Tick()
    {
        auto root = root_.get();
        if (!root) {
            Stop();
            return;
        }
        if (!root.XamlRoot()) return;
        const auto selected = SelectSource(root) ? SelectedSource() : winrt::hstring{};
        if (selected != sourceId_) {
            if (panel_) RemoveControls();
            sourceId_ = IsBridge(selected) ? selected : winrt::hstring{};
        }
        winrt::handle bridge(OpenEventW(SYNCHRONIZE, FALSE, RelayName()));
        if (sourceId_.empty() || !bridge) {
            session_ = nullptr;
            if (panel_) RemoveControls();
            return;
        }
        if (!manager_) {
            RequestSessionManager(root.Dispatcher());
            return;
        }
        if (!FindBridgeSession()) {
            if (panel_) RemoveControls();
            return;
        }
        if (!panel_ && !AddControls(root)) return;
        UpdateControls();
        if (!mounted_ && panel_.ActualHeight() > 0 && root.Visibility() == xaml::Visibility::Collapsed) {
            auto name = AttachmentName(GetCurrentProcessId()) + L".Card";
            mounted_.attach(CreateEventW(nullptr, TRUE, TRUE, name.c_str()));
        }
    }

    bool FindBridgeSession()
    {
        session_ = nullptr;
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
                dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Low, [weak, manager] {
                    if (auto self = weak.lock()) {
                        self->manager_ = manager;
                        self->requestingManager_ = false;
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
        if (!region || region.Name() != L"MediaTransportControlsRegion") return false;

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
        logo.Children().Append(appLogo_);
        header.Children().Append(logo);
        sourceTitle_ = controls::TextBlock{};
        sourceTitle_.FontSize(12);
        sourceTitle_.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        sourceTitle_.VerticalAlignment(xaml::VerticalAlignment::Center);
        SetCardText(sourceTitle_, IsAirPlay() ? L"SmtcEnhanced \u00b7 AirPlay" : L"SmtcEnhanced \u00b7 Android");
        controls::Grid::SetColumn(sourceTitle_, 1);
        header.Children().Append(sourceTitle_);
        nextSession_ = IconButton(controls::Symbol::Switch, L"Next media app");
        nextSession_.Width(switchSize);
        nextSession_.Height(switchSize);
        nextSession_.Visibility(xaml::Visibility::Collapsed);
        controls::Grid::SetColumn(nextSession_, 2);
        header.Children().Append(nextSession_);
        panel.Children().Append(header);

        controls::Grid body;
        body.Margin(xaml::Thickness{0, 8, 0, 0});
        controls::ColumnDefinition artColumn;
        artColumn.Width(xaml::GridLength{1, xaml::GridUnitType::Auto});
        controls::ColumnDefinition trackColumn;
        trackColumn.Width(xaml::GridLength{1, xaml::GridUnitType::Star});
        body.ColumnDefinitions().Append(artColumn);
        body.ColumnDefinitions().Append(trackColumn);
        controls::Button art;
        art.Width(76);
        art.Height(76);
        art.MinWidth(0);
        art.MinHeight(0);
        art.Padding(xaml::Thickness{0, 0, 0, 0});
        art.BorderThickness(xaml::Thickness{0, 0, 0, 0});
        art.CornerRadius(xaml::CornerRadius{4, 4, 4, 4});
        art.Background(xaml::Media::SolidColorBrush{winrt::Windows::UI::Colors::Transparent()});
        art.HorizontalContentAlignment(xaml::HorizontalAlignment::Stretch);
        art.VerticalContentAlignment(xaml::VerticalAlignment::Stretch);
        art.Margin(xaml::Thickness{0, 0, 12, 0});
        art.HorizontalAlignment(xaml::HorizontalAlignment::Left);
        art.VerticalAlignment(xaml::VerticalAlignment::Top);
        const auto openName = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE
            ? L"打开 Android 播放应用" : L"Open Android media app";
        xaml::Automation::AutomationProperties::SetName(art, openName);
        art.IsTabStop(!IsAirPlay());
        art.IsHitTestVisible(!IsAirPlay());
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
        title_.TextTrimming(xaml::TextTrimming::CharacterEllipsis);
        SetCardText(title_, AppId);
        artist_ = controls::TextBlock{};
        artist_.FontSize(11);
        artist_.Margin(xaml::Thickness{0, 2, 0, 0});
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
        timeline.Margin(xaml::Thickness{0, 3, 0, 4});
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
            button.Height(32);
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
        relay_.Height(32);
        relay_.HorizontalAlignment(xaml::HorizontalAlignment::Stretch);
        relay_.VerticalAlignment(xaml::VerticalAlignment::Center);
        xaml::Automation::AutomationProperties::SetName(relay_, relayName);
        controls::ToolTipService::SetToolTip(relay_, winrt::box_value(relayName));
        controls::Grid::SetColumn(relay_, 4);
        actions.Children().Append(relay_);
        track.Children().Append(actions);
        track.SizeChanged([coverSquare = winrt::make_weak(art)](auto const&, xaml::SizeChangedEventArgs const& args) {
            if (auto square = coverSquare.get()) {
                const double edge = args.NewSize().Height;
                if (edge > 0 && square.Height() != edge) {
                    square.Width(edge);
                    square.Height(edge);
                }
            }
        });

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
                if (auto self = weak.lock(); self && self->OwnsCard() && self->session_ && !self->IsAirPlay()) {
                    winrt::handle activate(OpenEventW(EVENT_MODIFY_STATE, FALSE, OpenActivity));
                    if (activate) SetEvent(activate.get());
                }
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
            try { if (auto self = weak.lock(); self && self->OwnsCard() && self->session_) self->session_.TrySkipPreviousAsync(); }
            catch (...) {}
        });
        play_.Click([weak](auto const&, auto const&) noexcept {
            try {
                if (auto self = weak.lock(); self && self->OwnsCard() && self->session_) {
                    if (self->playing_) self->session_.TryPauseAsync();
                    else self->session_.TryPlayAsync();
                }
            } catch (...) {}
        });
        next_.Click([weak](auto const&, auto const&) noexcept {
            try { if (auto self = weak.lock(); self && self->OwnsCard() && self->session_) self->session_.TrySkipNextAsync(); }
            catch (...) {}
        });
        nextSession_.Click([weak](auto const&, auto const&) noexcept {
            try {
                if (auto self = weak.lock(); self && self->OwnsCard()) {
                    if (auto command = self->NextSessionCommand(); command && command.CanExecute(nullptr)) command.Execute(nullptr);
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
        try {
            SetLayout(root, xaml::UIElement::VisibilityProperty(), winrt::box_value(xaml::Visibility::Collapsed));
            SizeToContent(region);
            if (auto host = sourceHost_.get()) SizeToContent(host);
        }
        catch (...) { RemoveControls(); throw; }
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
            auto min = timeline.MinSeekTime(), max = timeline.MaxSeekTime();
            if (max <= min) return;
            auto delta = std::chrono::duration_cast<foundation::TimeSpan>(forward ? 10s : -10s);
            session_.TryChangePlaybackPositionAsync(std::clamp(shownPosition_ + delta, min, max).count());
        }
    }

    void ToggleRelay()
    {
        if (!OwnsCard()) return;
        winrt::handle state(OpenEventW(EVENT_MODIFY_STATE, FALSE, RelayName()));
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
                SetTrackText(self->title_, properties.Title().empty() ? winrt::hstring{AppId} : properties.Title());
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

    void UpdateIdentity()
    {
        auto identity = ReadCardIdentity(sourceId_);
        if (identity.title.empty()) return;
        if (sourceTitle_.Text() != identity.title) SetCardText(sourceTitle_, identity.title);
        if (appIcon_ == identity.icon) return;
        appIcon_ = std::move(identity.icon);
        appLogo_.Source(nullptr);
        if (!appIcon_.empty()) {
            xaml::Media::Imaging::BitmapImage bitmap;
            appLogo_.Source(bitmap);
            LoadAppLogo(bitmap, appIcon_);
        }
    }

    void UpdateControls()
    {
        winrt::handle state(OpenEventW(SYNCHRONIZE, FALSE, RelayName()));
        bool canRelay = state && WaitForSingleObject(state.get(), 0) == WAIT_OBJECT_0;
        auto timeline = session_.GetTimelineProperties();
        auto playback = session_.GetPlaybackInfo();
        auto capabilities = playback ? playback.Controls() : nullptr;
        playing_ = playback && playback.PlaybackStatus() == media::GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing;
        previous_.IsEnabled(capabilities && capabilities.IsPreviousEnabled());
        next_.IsEnabled(capabilities && capabilities.IsNextEnabled());
        play_.IsEnabled(capabilities && (playing_ ? capabilities.IsPauseEnabled() : capabilities.IsPlayEnabled()));
        playIcon_.Glyph(IconGlyph(playing_ ? controls::Symbol::Pause : controls::Symbol::Play));
        auto switchCommand = NextSessionCommand();
        nextSession_.Visibility(switchCommand && switchCommand.CanExecute(nullptr)
            ? xaml::Visibility::Visible : xaml::Visibility::Collapsed);
        auto now = std::chrono::steady_clock::now();
        if (!readingMetadata_ && now >= metadataAt_) {
            readingMetadata_ = true;
            metadataAt_ = now + 1500ms;
            UpdateIdentity();
            ReadMetadata(weak_from_this(), panel_, session_);
        }
        auto start = timeline.StartTime();
        auto end = timeline.EndTime();
        auto position = timeline.Position();
        if (playing_) {
            auto rate = playback.PlaybackRate();
            auto elapsed = winrt::clock::now() - timeline.LastUpdatedTime();
            if (elapsed.count() > 0) {
                double speed = rate ? rate.Value() : 1.0;
                position += foundation::TimeSpan(static_cast<int64_t>(elapsed.count() * speed));
            }
        }
        double length = std::chrono::duration<double>(end - start).count();
        double elapsed = std::clamp(std::chrono::duration<double>(position - start).count(), 0.0, std::max(0.0, length));
        bool canSeek = playback && playback.Controls().IsPlaybackPositionEnabled()
            && timeline.MaxSeekTime() > timeline.MinSeekTime() && length > 0 && !IsAirPlay();
        shownPosition_ = start + std::chrono::duration_cast<foundation::TimeSpan>(std::chrono::duration<double>(elapsed));
        rewind_.IsEnabled(canRelay && capabilities && (capabilities.IsRewindEnabled() || canSeek));
        fastForward_.IsEnabled(canRelay && capabilities && (capabilities.IsFastForwardEnabled() || canSeek));
        updating_ = true;
        try {
            relay_.IsEnabled(static_cast<bool>(state));
            relay_.IsChecked(state && !canRelay);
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
    winrt::hstring sourceId_;
    std::optional<double> pendingSeek_;
    foundation::TimeSpan shownPosition_{};
    std::chrono::steady_clock::time_point seekAt_;
    std::chrono::steady_clock::time_point managerRetryAt_;
    std::chrono::steady_clock::time_point metadataAt_;
    std::wstring artworkKey_;
    std::vector<uint8_t> appIcon_;
    bool requestingManager_{};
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
