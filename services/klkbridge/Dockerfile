FROM python:3.13-alpine
RUN adduser -D -u 101 appuser && mkdir -p /data && chown 101:101 /data
WORKDIR /app
COPY app.py /app/app.py
USER 101:101
EXPOSE 8080
CMD ["python3", "/app/app.py"]
