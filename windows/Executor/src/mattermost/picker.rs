use super::*;

const MODAL: &str = "moreDmModal";
const TITLE: &str = "Direct Messages";
const SEARCH: &str = "Search for people";

#[derive(Debug, PartialEq)]
struct Person {
    user: String,
    display: Option<String>,
}

fn person<'a>(labels: impl IntoIterator<Item = &'a str>) -> Option<Person> {
    let mut user = None;
    let mut display = None;
    for label in labels {
        if let Some(handle) = label.strip_prefix('@') {
            // Group conversations render multiple @names on one line.
            if !username(handle) || user.replace(label.to_owned()).is_some() {
                return None;
            }
        } else if let Some(name) = label.strip_prefix("- ")
            && display_name(name)
            && display.replace(name.to_owned()).is_some()
        {
            return None;
        }
    }
    Some(Person {
        user: user?,
        display,
    })
}

fn unique<'a>(
    people: impl Iterator<Item = &'a Person> + Clone,
    recipient: &str,
) -> Result<usize, Failure> {
    let requested = recipient.to_lowercase();
    let mut matches = people.clone().enumerate().filter(|(_, row)| {
        if recipient.starts_with('@') {
            row.user.eq_ignore_ascii_case(recipient)
        } else {
            row.display
                .as_ref()
                .is_some_and(|name| name.to_lowercase() == requested)
        }
    });
    let (index, selected) = matches.next().ok_or(Failure::NoContact)?;
    if matches.next().is_some()
        || people
            .enumerate()
            .any(|(i, row)| i != index && selected.user.eq_ignore_ascii_case(&row.user))
    {
        return Err(Failure::Ambiguous);
    }
    Ok(index)
}

fn search_id(id: &str) -> bool {
    id.strip_prefix("react-select-")
        .and_then(|s| s.strip_suffix("-input"))
        .is_some_and(|n| (1..=6).contains(&n.len()) && n.bytes().all(|b| b.is_ascii_digit()))
}

fn remaining(label: &str) -> Option<u8> {
    static SLOTS: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"(?:\A|\s)You can add\s+([67])\s+more people\.?\z")
            .expect("fixed picker capacity")
    });
    SLOTS.captures(label.trim())?.get(1)?.as_str().parse().ok()
}

fn result_count(label: &str) -> Option<usize> {
    // The live region reports results. The visible member counter reports the
    // same page size, followed by the workspace size (not the result count).
    static COUNT: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\A([0-9]{1,4})\s+(?:results?\s+found for your search|of\s+[0-9][0-9,]*\s+members?)\.?\z")
            .expect("fixed picker result status")
    });
    let label = label.trim();
    if label == "No results found matching" || label.starts_with("No results found matching ") {
        return Some(0);
    }
    COUNT.captures(label)?.get(1)?.as_str().parse().ok()
}

fn selection(slots: u8, removed: &[String], expected: Option<&str>) -> bool {
    match (slots, removed, expected) {
        (7, [], None) => true,
        (6, [name], Some(user)) => name
            .strip_prefix('@')
            .unwrap_or(name)
            .eq_ignore_ascii_case(user.trim_start_matches('@')),
        _ => false,
    }
}

struct Picker {
    dialog: IUIAutomationElement,
    pid: u32,
    input: IUIAutomationElement,
    go: IUIAutomationElement,
    slots: u8,
    removed: Vec<String>,
    rows: Vec<(Person, IUIAutomationElement)>,
    count: Option<usize>,
}

enum Snapshot {
    Closed,
    Loading,
    Ready(Picker),
}

// With TreeScope_Subtree, a leaf may return S_OK and a null array. The windows
// bindings represent this as Error::empty(). Propagate all actual COM failures.
fn children(item: &IUIAutomationElement) -> ComResult<Vec<IUIAutomationElement>> {
    // SAFETY: This query populated descendants for the dialog only.
    unsafe {
        let items = match item.GetCachedChildren() {
            Err(error) if error.code() == windows::core::Error::empty().code() => {
                return Ok(vec![]);
            }
            result => result?,
        };
        let count = items.Length()?;
        if !(0..=128).contains(&count) {
            return Err(E_FAIL.into());
        }
        (0..count).map(|i| items.GetElement(i)).collect()
    }
}

fn row(children: &[IUIAutomationElement]) -> ComResult<Option<Person>> {
    let mut avatar = false;
    let mut labels = Vec::new();
    // SAFETY: Only immediate siblings in a single cached group identify a row.
    unsafe {
        for child in children {
            let role = child.CachedControlType()?;
            if role == UIA_ImageControlTypeId {
                avatar = true;
            } else if role == UIA_TextControlTypeId {
                let label = child.CachedName()?.to_string();
                if label.starts_with('@') || label.starts_with("- ") {
                    labels.push(label);
                }
            }
        }
    }
    Ok(if avatar {
        person(labels.iter().map(String::as_str))
    } else {
        None
    })
}

fn snapshot(window: &Window) -> ComResult<Snapshot> {
    // SAFETY: One scoped UIA snapshot. Never request the tree of the workspace
    // or chat. Only the descendants of moreDmModal are cached.
    unsafe {
        let id = window
            .client
            .CreatePropertyCondition(UIA_AutomationIdPropertyId, &MODAL.into())?;
        let shown = window
            .client
            .CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?;
        let condition = window.client.CreateAndCondition(&id, &shown)?;
        let cache = window.client.CreateCacheRequest()?;
        cache.SetTreeScope(TreeScope_Subtree)?;
        for property in [
            UIA_AutomationIdPropertyId,
            UIA_ControlTypePropertyId,
            UIA_ProcessIdPropertyId,
            UIA_NamePropertyId,
            UIA_IsEnabledPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_IsPasswordPropertyId,
        ] {
            cache.AddProperty(property)?;
        }
        let matches = window
            .root
            .FindAllBuildCache(TreeScope_Descendants, &condition, &cache)?;
        match matches.Length()? {
            0 => return Ok(Snapshot::Closed),
            1 => {}
            _ => return Err(E_FAIL.into()),
        }
        let dialog = matches.GetElement(0)?;
        if dialog.CachedControlType()? != UIA_WindowControlTypeId
            || dialog.CachedName()? != TITLE
            || dialog.CachedAutomationId()? != MODAL
            || !visible(&dialog)?
        {
            return Err(E_FAIL.into());
        }
        let pid = dialog.CachedProcessId()? as u32;
        let mut nodes = children(&dialog)?;
        let mut visited = 0;
        let mut header = false;
        let mut input = None;
        let mut go = None;
        let mut slots = None;
        let mut removed = vec![];
        let mut rows = vec![];
        let mut count = None;
        while let Some(item) = nodes.pop() {
            visited += 1;
            if visited > 1024
                || item.CachedProcessId()? as u32 != pid
                || item.CachedIsPassword()?.as_bool()
            {
                return Err(E_FAIL.into());
            }
            let role = item.CachedControlType()?;
            let id = item.CachedAutomationId()?.to_string();
            let name = item.CachedName()?.to_string();
            let descendants = children(&item)?;
            if id == "genericModalLabel" {
                if header
                    || name != TITLE
                    || !visible(&item)?
                    || ![
                        UIA_TextControlTypeId,
                        UIA_HeaderControlTypeId,
                        UIA_GroupControlTypeId,
                    ]
                    .contains(&role)
                {
                    return Err(E_FAIL.into());
                }
                header = true;
            } else if id == "saveItems" {
                if go.is_some()
                    || role != UIA_ButtonControlTypeId
                    || name != "Go"
                    || item.CachedIsOffscreen()?.as_bool()
                {
                    return Err(E_FAIL.into());
                }
                go = Some(item);
            } else if role == UIA_ComboBoxControlTypeId {
                if input.is_some() || !search_id(&id) || name != SEARCH || !visible(&item)? {
                    return Err(E_FAIL.into());
                }
                input = Some(item);
            } else if role == UIA_ButtonControlTypeId {
                if let Some(label) = name.strip_prefix("Remove ") {
                    removed.push(label.to_owned());
                }
            } else if role == UIA_TextControlTypeId || role == UIA_StatusBarControlTypeId {
                if let Some(left) = remaining(&name)
                    && slots.replace(left).is_some()
                {
                    return Err(E_FAIL.into());
                }
                if let Some(n) = result_count(&name)
                    && count.replace(n).is_some_and(|prior| prior != n)
                {
                    return Ok(Snapshot::Loading);
                }
            } else if role == UIA_GroupControlTypeId
                && let Some(person) = row(&descendants)?
            {
                rows.push((person, item));
            }
            nodes.extend(descendants);
        }
        let (true, Some(input), Some(go), Some(slots)) = (header, input, go, slots) else {
            return Ok(Snapshot::Loading);
        };
        Ok(Snapshot::Ready(Picker {
            dialog,
            pid,
            input,
            go,
            slots,
            removed,
            rows,
            count,
        }))
    }
}

// An existing picker may contain a private search or selections. Resolve only
// its dialog and combobox. Do not read the input value or the list of people.
fn people_input(window: &Window) -> ComResult<(IUIAutomationElement, u32)> {
    // SAFETY: Both searches are scoped to the verified app and require one match.
    unsafe {
        let client = &window.client;
        let shown = client.CreatePropertyCondition(UIA_IsOffscreenPropertyId, &false.into())?;
        let id = client.CreatePropertyCondition(UIA_AutomationIdPropertyId, &MODAL.into())?;
        let dialogs = window.root.FindAll(
            TreeScope_Descendants,
            &client.CreateAndCondition(&id, &shown)?,
        )?;
        if dialogs.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let dialog = dialogs.GetElement(0)?;
        if dialog.CurrentControlType()? != UIA_WindowControlTypeId
            || dialog.CurrentName()? != TITLE
            || !dialog.CurrentIsEnabled()?.as_bool()
            || dialog.CurrentIsPassword()?.as_bool()
        {
            return Err(E_FAIL.into());
        }
        let pid = dialog.CurrentProcessId()? as u32;
        let role = client.CreatePropertyCondition(
            UIA_ControlTypePropertyId,
            &UIA_ComboBoxControlTypeId.0.into(),
        )?;
        let fields = dialog.FindAll(
            TreeScope_Descendants,
            &client.CreateAndCondition(&role, &shown)?,
        )?;
        if fields.Length()? != 1 {
            return Err(E_FAIL.into());
        }
        let input = fields.GetElement(0)?;
        if input.CurrentProcessId()? as u32 != pid
            || !search_id(&input.CurrentAutomationId()?.to_string())
            || input.CurrentName()? != SEARCH
            || !input.CurrentIsKeyboardFocusable()?.as_bool()
        {
            return Err(E_FAIL.into());
        }
        Ok((input, pid))
    }
}

pub(super) fn focus_people(
    window: &Window,
    target: &Target,
    observed: &crate::navigation::Observation<'_>,
) -> Result<(), Failure> {
    let (field, pid) = people_input(window).map_err(|_| Failure::Changed)?;
    let _renderer = mattermost_process(pid)?;
    observed
        .check(&window.client, &field)
        .map_err(|_| Failure::Changed)?;
    // SAFETY: Only the exact, live search field can receive keyboard focus.
    // No Value, SelectionItem, Invoke or legacy action is used.
    unsafe {
        if !field
            .CurrentHasKeyboardFocus()
            .map_err(|_| Failure::Changed)?
            .as_bool()
        {
            target.check()?;
            field.SetFocus().map_err(|_| Failure::Failed)?;
        }
    }
    target.check()
}

pub(super) fn require_closed(window: &Window) -> Result<(), Failure> {
    if !matches!(snapshot(window), Ok(Snapshot::Closed)) {
        return Err(Failure::Changed);
    }
    Ok(())
}

// Navigation ends here. It cannot enter a query, pick a person, or press Go.
pub(super) fn verify_empty(window: &Window, target: &Target, pid: u32) -> Result<(), Failure> {
    let until = Instant::now() + Duration::from_millis(1600);
    loop {
        target.check()?;
        match snapshot(window).map_err(|_| Failure::Changed)? {
            Snapshot::Ready(picker) if picker.pid == pid => {
                picker.empty()?;
                // SAFETY: Read only the verified picker combobox. Discard its value.
                let empty = unsafe {
                    picker
                        .input
                        .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
                        .and_then(|field| field.CurrentValue())
                        .is_ok_and(|value| value.is_empty())
                };
                if !empty {
                    return Err(Failure::Changed);
                }
                return target.check();
            }
            Snapshot::Closed | Snapshot::Loading if Instant::now() < until => {
                thread::sleep(Duration::from_millis(35));
            }
            _ => return Err(Failure::Changed),
        }
    }
}

fn ready(window: &Window, target: &Target) -> Result<Option<Picker>, Failure> {
    let until = Instant::now() + Duration::from_millis(350);
    let mut loading = false;
    loop {
        target.check()?;
        match snapshot(window).map_err(|_| Failure::Denied)? {
            Snapshot::Ready(picker) => return Ok(Some(picker)),
            Snapshot::Closed if !loading => return Ok(None),
            Snapshot::Loading if Instant::now() < until => {
                loading = true;
                thread::sleep(Duration::from_millis(35));
            }
            _ => return Err(Failure::Changed),
        }
    }
}

fn same(
    window: &Window,
    before: &IUIAutomationElement,
    after: &IUIAutomationElement,
) -> Result<bool, Failure> {
    // SAFETY: Both runtime IDs came from this client and foreground HWND.
    unsafe { window.client.CompareElements(before, after) }
        .map(|same| same.as_bool())
        .map_err(|_| Failure::Changed)
}

fn complete_page(reported: Option<usize>, rows: usize) -> Result<bool, Failure> {
    if reported != Some(rows) {
        return Ok(false);
    }
    // A full page cannot prove uniqueness. Use the normal correction flow
    // so an unchanged Glide-owned query is cleared before asking for a handle.
    if rows >= 50 {
        return Err(Failure::Ambiguous);
    }
    Ok(true)
}

impl Picker {
    fn refresh(&self, window: &Window, target: &Target) -> Result<Self, Failure> {
        let current = ready(window, target)?.ok_or(Failure::Changed)?;
        if current.pid != self.pid
            || !same(window, &self.dialog, &current.dialog)?
            || !same(window, &self.input, &current.input)?
            || !same(window, &self.go, &current.go)?
        {
            return Err(Failure::Changed);
        }
        Ok(current)
    }

    fn empty(&self) -> Result<(), Failure> {
        if !selection(self.slots, &self.removed, None) {
            return Err(Failure::Changed);
        }
        Ok(())
    }

    fn result(&self, recipient: &str) -> Result<Option<usize>, Failure> {
        if !complete_page(self.count, self.rows.len())? {
            return Ok(None);
        }
        unique(self.rows.iter().map(|r| &r.0), recipient).map(Some)
    }
}

struct Query {
    value: BSTR,
    owned: bool,
}

impl Query {
    fn new(existing: BSTR, recipient: &str) -> Result<Self, Failure> {
        let value = BSTR::from(recipient.strip_prefix('@').unwrap_or(recipient));
        if existing.is_empty() {
            Ok(Self { value, owned: true })
        } else if existing == value || existing == recipient {
            Ok(Self {
                value: existing,
                owned: false,
            })
        } else {
            Err(Failure::Changed)
        }
    }
}

pub(super) fn select(
    window: &Window,
    target: &Target,
    recipient: &str,
) -> Result<Option<String>, Failure> {
    let Some(original) = ready(window, target)? else {
        return Ok(None);
    };
    let _renderer = mattermost_process(original.pid)?;
    original.empty()?;
    // SAFETY: Search only an empty, validated picker combobox. An already
    // matching user search can supply results but must never be overwritten.
    let (input, query) = unsafe {
        let input = original
            .input
            .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
            .map_err(|_| Failure::Denied)?;
        original.refresh(window, target)?.empty()?;
        if input
            .CurrentIsReadOnly()
            .map_err(|_| Failure::Denied)?
            .as_bool()
        {
            return Err(Failure::Changed);
        }
        let query = Query::new(
            input.CurrentValue().map_err(|_| Failure::Changed)?,
            recipient,
        )?;
        if query.owned {
            target.check()?;
            input.SetValue(&query.value).map_err(|_| Failure::Changed)?;
        }
        (input, query)
    };

    // Mattermost debounces profile search for 250 ms. Require the complete
    // result set and the same exact row in two subsequent snapshots.
    let deadline = Instant::now() + Duration::from_millis(1600);
    // An existing matching query may have just been typed by the user.
    thread::sleep(Duration::from_millis(300));
    let mut previous: Option<(Person, IUIAutomationElement)> = None;
    let chosen = loop {
        let mut current = original.refresh(window, target)?;
        current.empty()?;
        // SAFETY: refresh verified the original picker and input runtime IDs.
        if unsafe { input.CurrentValue() }.map_err(|_| Failure::Changed)? != query.value {
            return Err(Failure::Changed);
        }
        match current.result(recipient) {
            Ok(None) | Err(Failure::NoContact) if Instant::now() < deadline => previous = None,
            Err(error @ (Failure::NoContact | Failure::Ambiguous)) => {
                if query.owned {
                    // Before any row action, recheck the complete outcome, empty
                    // selection and exact search text. Never clear a changed field.
                    let check = original.refresh(window, target)?;
                    check.empty()?;
                    if check.result(recipient).as_ref().err() != Some(&error) {
                        return Err(Failure::Changed);
                    }
                    // SAFETY: Only this unchanged, originally empty search belongs to us.
                    unsafe {
                        if input
                            .CurrentIsReadOnly()
                            .map_err(|_| Failure::Changed)?
                            .as_bool()
                            || input.CurrentValue().map_err(|_| Failure::Changed)? != query.value
                        {
                            return Err(Failure::Changed);
                        }
                        target.check()?;
                        // Use a real zero-length BSTR rather than a null search value.
                        let empty =
                            windows::Win32::Foundation::SysAllocString(windows::core::w!(""));
                        input.SetValue(&empty).map_err(|_| Failure::Changed)?;
                    }
                }
                return Err(error);
            }
            Err(error) => return Err(error),
            Ok(None) => return Err(Failure::Changed),
            Ok(Some(i)) => {
                if Instant::now() >= deadline {
                    return Err(Failure::Changed);
                }
                let (person, row) = current.rows.swap_remove(i);
                if !visible(&row).map_err(|_| Failure::Changed)? {
                    return Err(Failure::Denied);
                }
                if let Some((prior, element)) = &previous
                    && person == *prior
                    && same(window, element, &row)?
                {
                    navigate(target, &row)?;
                    break person.user;
                }
                previous = Some((person, row));
            }
        }
        thread::sleep(Duration::from_millis(60));
    };

    // Never retry a row action. Go is allowed only after the selection count
    // changes from zero to one and its sole Remove button identifies our user.
    let deadline = Instant::now() + Duration::from_millis(600);
    let mut confirmed = false;
    loop {
        let current = original.refresh(window, target)?;
        if Instant::now() >= deadline {
            return Err(Failure::Changed);
        }
        if selection(current.slots, &current.removed, Some(&chosen)) {
            // SAFETY: The same UIA input must clear on selection. Wait for the
            // render to settle, but reject any new search or changed selection.
            let value = unsafe { input.CurrentValue() }.map_err(|_| Failure::Changed)?;
            if !value.is_empty() && value != query.value {
                return Err(Failure::Changed);
            }
            if value.is_empty() && visible(&current.go).map_err(|_| Failure::Changed)? {
                if confirmed {
                    navigate(target, &current.go)?;
                    return Ok(Some(chosen));
                }
                confirmed = true;
            } else if confirmed {
                return Err(Failure::Changed);
            }
        } else if confirmed || !current.removed.is_empty() {
            return Err(Failure::Changed);
        }
        thread::sleep(Duration::from_millis(40));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_the_picker_combobox_can_receive_people_focus() {
        assert!(search_id("react-select-1-input"));
        assert!(search_id("react-select-123456-input"));
        for id in [
            "post_textbox",
            "saveItems",
            "react-select--input",
            "react-select-1234567-input",
            "react-select-1-option",
            "react-select-1-input-more",
            "react-select-foo-input",
        ] {
            assert!(!search_id(id));
        }
    }

    #[test]
    fn only_an_initially_empty_field_belongs_to_glide() {
        let query = Query::new(BSTR::new(), "@jdoe").unwrap();
        assert!(query.owned && query.value == "jdoe");
        for value in ["@jdoe", "jdoe"] {
            let existing = Query::new(value.into(), "@jdoe").unwrap();
            assert!(!existing.owned && existing.value == value);
        }
        assert!(!Query::new("Jamie Doe".into(), "Jamie Doe").unwrap().owned);
        for other in [" ", "jdo", "JDOE", "jdoe ", "@other"] {
            assert!(matches!(
                Query::new(other.into(), "@jdoe"),
                Err(Failure::Changed)
            ));
        }
    }

    #[test]
    fn incomplete_result_pages_cannot_authorize_selection() {
        assert_eq!(complete_page(None, 1), Ok(false));
        assert_eq!(complete_page(Some(1), 2), Ok(false));
        assert_eq!(complete_page(Some(2), 1), Ok(false));
        assert_eq!(complete_page(Some(0), 0), Ok(true));
        assert_eq!(complete_page(Some(49), 49), Ok(true));
        assert_eq!(complete_page(Some(50), 50), Err(Failure::Ambiguous));
        assert_eq!(complete_page(Some(51), 51), Err(Failure::Ambiguous));
    }

    #[test]
    fn parses_only_known_result_labels_and_page_counts() {
        assert_eq!(result_count("1 result found for your search."), Some(1));
        assert_eq!(result_count(" 3 results found for your search "), Some(3));
        assert_eq!(result_count("3 of 22 members"), Some(3));
        assert_eq!(result_count("12 of 1,032 members"), Some(12));
        assert_eq!(result_count("No results found matching Jamie"), Some(0));
        for label in ["22 members", "3 of 22", "3 of 22 channels", "Loading..."] {
            assert_eq!(result_count(label), None);
        }
    }

    #[test]
    #[ignore = "Reads an existing visible Mattermost picker. No activation, input or invocation."]
    fn reads_open_picker_without_actions() {
        use windows::Win32::{
            System::Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize},
            UI::WindowsAndMessaging::{
                GetForegroundWindow, GetWindowThreadProcessId, IsIconic, IsWindowVisible,
            },
        };
        fn read() -> Result<(), Failure> {
            let handle = match std::env::var("GLIDE_TEST_MATTERMOST_HWND") {
                Ok(value) => value.parse::<isize>().map_err(|_| Failure::Denied)?,
                // SAFETY: Reads the existing foreground handle without changing focus.
                Err(_) => unsafe { GetForegroundWindow() }.0 as isize,
            };
            let mut target = Target {
                window: handle,
                pid: 0,
                expires: 0,
            };
            let hwnd = target.hwnd();
            // SAFETY: Windows validates the handle and only writes into this PID variable.
            unsafe {
                if !IsWindowVisible(hwnd).as_bool()
                    || IsIconic(hwnd).as_bool()
                    || GetWindowThreadProcessId(hwnd, Some(&mut target.pid)) == 0
                {
                    return Err(Failure::Denied);
                }
            }
            let _app = mattermost_process(target.pid)?;
            let window = Window::bind(&target).map_err(|_| Failure::Denied)?;
            let Snapshot::Ready(picker) = snapshot(&window).map_err(|_| Failure::Denied)? else {
                return Err(Failure::Changed);
            };
            let _renderer = mattermost_process(picker.pid)?;
            if picker.count != Some(picker.rows.len()) || picker.rows.is_empty() {
                return Err(Failure::Changed);
            }
            // SAFETY: Only inspect supported patterns. Never invoke or read field contents.
            unsafe {
                let can_select = |item: &IUIAutomationElement| {
                    item.GetCurrentPatternAs::<IUIAutomationInvokePattern>(UIA_InvokePatternId)
                        .is_ok()
                        || item
                            .GetCurrentPatternAs::<IUIAutomationLegacyIAccessiblePattern>(
                                UIA_LegacyIAccessiblePatternId,
                            )
                            .is_ok()
                };
                assert!(
                    picker.rows.iter().all(|(_, item)| can_select(item)),
                    "Missing row action"
                );
                assert!(can_select(&picker.go), "Missing Go action");
                assert!(
                    picker
                        .input
                        .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
                        .is_ok(),
                    "Missing search field pattern"
                );
            }
            Ok(())
        }

        // SAFETY: Initialize this test thread's COM apartment before reading UIA.
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap() };
        let result = read();
        // SAFETY: read dropped all UIA resources on this thread.
        unsafe { CoUninitialize() };
        assert!(
            result.is_ok(),
            "Could not verify a complete visible picker."
        );
    }

    #[test]
    fn matches_one_complete_name_in_a_single_person_row() {
        let people = [
            person(["@jdoe", "- Jamie Doe", "jdoe@example.org"]).unwrap(),
            person(["@jamie", "- Jamie Doe Jr"]).unwrap(),
        ];
        assert_eq!(unique(people.iter(), "jamie doe"), Ok(0));
        assert_eq!(unique(people.iter(), "@JAMIE"), Ok(1));
        for partial in ["Jamie", "jdoe", "@jd", "jdoe@example.org"] {
            assert_eq!(unique(people.iter(), partial), Err(Failure::NoContact));
        }
        assert!(person(["@one, @two", "- Jamie Doe"]).is_none());
        assert!(person(["@one", "@two"]).is_none());
        assert!(person(["- Jamie Doe", "user@example.org"]).is_none());
    }

    #[test]
    fn duplicate_rows_or_display_names_stop_selection() {
        let mut people = [
            person(["@a", "- Jamie Doe"]).unwrap(),
            person(["@b", "- Jamie Doe"]).unwrap(),
        ];
        assert_eq!(unique(people.iter(), "Jamie Doe"), Err(Failure::Ambiguous));
        people[1] = person(["@a", "- Sam Doe"]).unwrap();
        assert_eq!(unique(people.iter(), "@a"), Err(Failure::Ambiguous));
        assert_eq!(unique(people.iter(), "Jamie Doe"), Err(Failure::Ambiguous));
    }

    #[test]
    fn selection_count_and_remove_label_must_agree() {
        assert_eq!(
            remaining("Use arrows. You can add 7 more people. "),
            Some(7)
        );
        assert_eq!(remaining("You can add 6 more people."), Some(6));
        assert_eq!(remaining("You can add 16 more people."), None);
        let one = ["jdoe".to_string()];
        assert!(selection(7, &[], None));
        assert!(selection(6, &one, Some("@jdoe")));
        assert!(!selection(7, &one, None));
        assert!(!selection(6, &one, None));
        assert!(!selection(6, &[], Some("@jdoe")));
        assert!(!selection(6, &one, Some("@other")));
        assert!(!selection(6, &["a".into(), "b".into()], Some("@a")));
        assert!(search_id("react-select-3-input"));
        assert!(!search_id("react-select-3-input-2"));
        assert!(!search_id("react-select-foo-input"));
    }
}
