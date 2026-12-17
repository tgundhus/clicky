//! Chromium may return a new MSAA proxy on every traversal. Compare the
//! underlying IAccessible2 object ID within the same signed renderer instead.
//! ABI: https://github.com/LinuxA11y/IAccessible2/blob/master/api/Accessible2.idl
use crate::Failure;
use std::ffi::c_void;
use windows::{
    Win32::{
        Foundation::HWND,
        System::Com::IServiceProvider,
        UI::Accessibility::{IAccessible, IAccessible_Vtbl, WindowFromAccessibleObject},
    },
    core::{GUID, HRESULT, IUnknown, Interface},
};

#[derive(Clone)]
#[repr(transparent)]
struct Accessible2(IUnknown);

#[repr(C)]
struct Accessible2Vtable {
    base: IAccessible_Vtbl,
    relations_through_group_position: [usize; 7],
    states: unsafe extern "system" fn(*mut c_void, *mut i32) -> HRESULT,
    extended_roles_and_states: [usize; 5],
    unique_id: unsafe extern "system" fn(*mut c_void, *mut i32) -> HRESULT,
}

// SAFETY: The published IAccessible2 ABI extends IAccessible. This prefix
// covers slots through get_uniqueID. Both properties return a Windows LONG.
unsafe impl Interface for Accessible2 {
    type Vtable = Accessible2Vtable;
    const IID: GUID = GUID::from_u128(0xe89f726e_c4f4_4c19_bb19_b647d7fa8478);
}

fn service(node: &IAccessible) -> Result<Accessible2, Failure> {
    let provider: IServiceProvider = node.cast().map_err(|_| Failure::Changed)?;
    // SAFETY: QueryService enforces the IID of the resulting COM interface.
    unsafe { provider.QueryService::<Accessible2>(&IAccessible::IID) }.map_err(|_| Failure::Changed)
}

pub(super) fn id(node: &IAccessible, host: HWND) -> Result<i32, Failure> {
    let mut owner = HWND::default();
    // SAFETY: Read the HWND associated with this object into a local output.
    unsafe { WindowFromAccessibleObject(node, Some(&mut owner)) }.map_err(|_| Failure::Changed)?;
    if owner != host {
        return Err(Failure::Changed);
    }
    let accessible = service(node)?;
    let mut id = 0;
    // SAFETY: The interface and one writable LONG live through the call.
    let result = unsafe { (accessible.vtable().unique_id)(accessible.as_raw(), &mut id) };
    if result.0 != 0 || id == 0 {
        return Err(Failure::Changed);
    }
    Ok(id)
}

pub(super) fn editable(node: &IAccessible) -> Result<bool, Failure> {
    const IA2_STATE_EDITABLE: i32 = 0x8;
    let accessible = service(node)?;
    let mut states = 0;
    // SAFETY: The live interface writes one Windows LONG. S_FALSE is insufficient.
    let result = unsafe { (accessible.vtable().states)(accessible.as_raw(), &mut states) };
    if result.0 != 0 {
        return Err(Failure::Changed);
    }
    Ok(states & IA2_STATE_EDITABLE != 0)
}
