#ifndef FABRICLIFT_PEER_H
#define FABRICLIFT_PEER_H
BOOL prepare_peer_security(void);
HRESULT initialize_com_security(void);
DWORD rpc_dispatch_pid(void);
BOOL pin_peer(DWORD pid);
BOOL peer_alive(void);
BOOL same_split_flow(void);
BOOL random_challenge(WCHAR out[64]);
#endif
