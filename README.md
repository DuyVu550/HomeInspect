# HomeInspect MVP

Dự án Backend xây dựng trên nền tảng .NET 8 hỗ trợ quản lý và kiểm định bất động sản/phòng. Hệ thống tích hợp xác thực JWT, lưu trữ đa hình ảnh qua MinIO, xử lý phân tích hình ảnh bằng Gemini AI theo mô hình Event-Driven dựa trên Kafka Outbox Pattern, theo dõi trạng thái công việc qua Redis Cache và quản lý lịch sử kiểm định.

## Cấu Trúc Các Dự Án Component

- HomeInspect.API: Dự án Web API chính, cung cấp giao diện Swagger và các HTTP Endpoints.
- HomeInspect.Domain: Chứa các thực thể (Entities), Enum và quy tắc nghiệp vụ cốt lõi (Core Domain).
- HomeInspect.Contracts: Định nghĩa các hợp đồng dữ liệu (DTOs, Request, Response, Events).
- HomeInspect.Application: Chứa các Interfaces (Ports), Use Cases và logic gom nhóm dữ liệu.
- HomeInspect.Infrastructure: Cung cấp cài đặt hạ tầng thực tế gồm EF Core MySQL, JWT, MinIO, Redis, Gemini AI Client và Kafka Outbox Publisher.
- HomeInspect.AnalysisWorker: Tiến trình chạy ngầm (Kafka Consumer) thực hiện quy trình phân tích hình ảnh qua AI.
- HomeInspect.Tests: Dự án chứa các kịch bản kiểm thử tự động (Unit Tests).

## Khởi Chạy Ứng Dụng

1. Sao chép file .env.example thành file .env và cập nhật lại các thông số cấu hình phù hợp.
2. Chạy lệnh: docker compose up --build
3. Truy cập địa chỉ Swagger UI tại: http://localhost:8080/swagger

Tất cả các API đều sử dụng tiền tố /api/v1. Luồng xử lý tiêu chuẩn:
1. Đăng ký/Đăng nhập tại /api/v1/auth để lấy JWT Access Token.
2. Tạo bất động sản và phòng tại /api/v1/properties.
3. Tạo lượt kiểm định, tải lên tối đa 25 hình ảnh (định dạng JPEG/PNG/WebP) qua multipart field files và yêu cầu phân tích.
4. Kiểm tra trạng thái tiến độ tại /api/v1/inspections/{id}/status (hệ thống sẽ ưu tiên lấy từ Redis Cache, nếu không có sẽ truy vấn fallback về Database).
5. Truy xuất các đề xuất và lịch sử kiểm định phòng tại các endpoints dưới /api/v1/inspections.

## Cấu Hình Môi Trường

Hệ thống sử dụng các khóa cấu hình chuẩn của ASP.NET Core (sử dụng dấu gạch dưới đôi __ cho các cấp lồng nhau). Các khóa cấu hình quan trọng bao gồm:
- ConnectionStrings__MySql: Chuỗi kết nối đến cơ sở dữ liệu MySQL.
- ConnectionStrings__Redis: Chuỗi kết nối đến Redis Server.
- Jwt__Secret: Khóa bí mật dùng để ký và xác thực JWT Token.
- Kafka__BootstrapServers: Địa chỉ máy chủ Kafka.
- Minio__Endpoint, Minio__AccessKey, Minio__SecretKey: Thông tin kết nối MinIO Object Storage.
- Gemini__ApiKey: Khóa API sử dụng dịch vụ Gemini AI.

Lưu ý: Tuyệt đối không đưa file .env chứa thông tin bí mật lên hệ thống quản lý mã nguồn Git.

## Cơ Sở Dữ Liệu

Trong phiên bản MVP, hệ thống tự động gọi hàm EnsureCreated của EF Core khi khởi chạy ứng dụng để tạo ngay cấu trúc cơ sở dữ liệu trên Docker Compose. Trong môi trường sản phẩm (Production), cần thay thế bằng việc áp dụng các bản Migration (EF Core Migrations) được kiểm duyệt nghiêm ngặt.

## Kiểm Thử Và Xác Minh

1. Kiểm tra biên dịch toàn bộ Solution: dotnet build HomeInspect.sln
2. Chạy toàn bộ bộ kiểm thử tự động: dotnet test HomeInspect.sln
3. Kiểm tra tính hợp lệ của cấu hình Docker: docker compose config
