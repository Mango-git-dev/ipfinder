# IP Finder

Xem game (hoặc ứng dụng bất kỳ) đang nối tới IP và port nào.

## Dùng

1. Chạy `IPFinder.exe`, bấm Yes khi Windows hỏi quyền Administrator (cần để đọc sự kiện mạng của kernel).
2. Vào trận. Game toàn màn hình được tự nhận; game chạy cửa sổ thì chọn ở danh sách bên trái.
3. Dòng chữ xanh lớn là server có khả năng cao nhất. Bấm **Copy IP:port** để copy.

## Mẹo

- **Tìm kiếm** (Ctrl+F, Esc để xóa): theo tên app, PID, IP, port, host, nhà mạng, quốc gia; gõ không dấu cũng được.
  Host tra ngược, nhà mạng và quốc gia chỉ tìm được với app đã từng xem.
- **Bôi đen**: kéo chuột trên bất kỳ ô nào trong bảng hoặc dòng chữ phía trên rồi Ctrl+C. Bấm một lần là chọn cả ô.
- **Xem đủ host name**: bấm vào ô để nó nới ra, hoặc rê chuột lên dòng. Chuột phải để copy từng phần.
- **Thu nhỏ**: cửa sổ hẹp dần sẽ ẩn bớt cột phụ; nhỏ nhất chỉ còn khung IP, hợp với "Luôn nổi trên cùng".

## Cách hoạt động

- Đọc sự kiện TCP/UDP từ Windows (ETW, `Microsoft-Windows-Kernel-Network`). Mỗi sự kiện có sẵn PID, IP và port,
  nên thấy được cả server UDP mà `netstat` không hiện.
- Không cài driver, không can thiệp vào game.
- **Host name**: lấy từ truy vấn DNS mà chính game đã gửi. Nếu không có thì tra ngược từ IP, tên có dấu `~` phía trước
  (thường là tên máy của nhà mạng, kém chính xác hơn).
- **Nhà mạng, quốc gia**: hỏi dịch vụ miễn phí ip-api.com (chỉ cho mục đích phi thương mại, qua HTTP không mã hóa).
  App chỉ gửi các IP của ứng dụng đang chọn. Bỏ tick **Tra host, quốc gia** để không gửi gì ra ngoài.
- Server chính được chọn theo: gói đều hai chiều, ưu tiên UDP, hạ điểm cổng web (80/443) và bỏ qua DNS.

## Giới hạn

- Cloudflare và Fastly dùng một IP cho nhiều nước, nên app ghi "Toàn cầu (CDN)" thay vì một nước cụ thể.
- Quốc gia là ước tính theo cơ sở dữ liệu IP, đôi khi sai với vị trí thật của server.
- IP, port, số byte là số liệu thật; còn "server chính" là suy đoán. Voice chat trong game cũng là UDP đều,
  nên nếu nghi ngờ hãy so với các dòng khác trong bảng.
- Nếu game dùng relay hoặc proxy (ví dụ Steam Datagram Relay), IP thấy được là của relay.
- Phần mềm giảm ping/VPN có thể khiến lưu lượng hiện dưới tên phần mềm đó thay vì tên game.

## Build lại

Chạy `build.cmd`. Dùng trình biên dịch có sẵn trong Windows, không cần cài thêm.
